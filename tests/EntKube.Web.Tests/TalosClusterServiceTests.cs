using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Building a Talos cluster from machines an operator adds by address, and changing which
/// machines it is made of afterwards.
///
/// <para>The machines here are pretend: <see cref="PretendMachines"/> answers <c>talosctl</c>'s
/// commands the way Talos 1.14.7 was seen to on a real rig, and records what it was asked. So
/// these tests show what EntKube decides and in which order it asks. Whether Talos does what it
/// is asked was checked against real machines, not here.</para>
/// </summary>
public class TalosClusterServiceTests : IDisposable
{
    private static readonly byte[] RootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(RootKey);
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly PretendMachines machines = new();
    private readonly InMemorySnapshotStore store = new();
    private readonly Guid storageLinkId = Guid.NewGuid();

    public TalosClusterServiceTests()
    {
        using ApplicationDbContext db = testDb.CreateContext();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "rack", Slug = $"rack-{tenantId:N}" });
        db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    private TalosClusterService Build() =>
        new TalosClusterService(testDb.Factory, testDb.CreateVaultService(), machines.RunAsync, store,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

    private NewTalosCluster Request(int controlPlanes = 3, string address = "10.0.0.21", string? fingerprint = "console-fp=") =>
        new NewTalosCluster(environmentId, "rack-one", "https://10.0.0.10:6443", "1.37.1", controlPlanes,
            InstallDisk: "/dev/sda", FirstMachineAddress: address, FirstMachineFingerprint: fingerprint, RegistryMirrors: []);

    /// <summary>
    /// Create a cluster on 10.0.0.21 and return its id, for the tests about what comes after.
    /// It has somewhere to keep snapshots unless the test is about not having that.
    /// </summary>
    private async Task<Guid> ACluster(int controlPlanes = 3, bool withSnapshotDestination = true)
    {
        machines.Waiting("10.0.0.21");
        BareMetalOutcome created = await Build().CreateAsync(tenantId, Request(controlPlanes));
        created.Succeeded.Should().BeTrue(created.Message);

        if (withSnapshotDestination)
        {
            (await Build().SetSnapshotDestinationAsync(tenantId, created.ClusterId!.Value, storageLinkId)).Succeeded.Should().BeTrue();
        }

        machines.Asked.Clear();
        return created.ClusterId!.Value;
    }

    private async Task<BareMetalCluster> Stored(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.Include(b => b.Machines).Include(b => b.Cluster).SingleAsync(b => b.ClusterId == clusterId);
    }

    // ──────── Creating a cluster ────────

    [Fact]
    public async Task Create_OnAWaitingMachine_EndsWithARegisteredClusterAndItsFirstControlPlane()
    {
        // Arrange
        machines.Waiting("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert — a cluster like any other: a row, a kubeconfig in the vault, ready for a blueprint.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.Cluster.ProvisioningStatus.Should().Be(ClusterProvisioningStatus.Provisioned);
        stored.Cluster.ApiServerUrl.Should().Be("https://10.0.0.10:6443");
        stored.Cluster.KubeconfigSecretId.Should().NotBeNull();
        stored.Machines.Should().ContainSingle().Which.State.Should().Be(BareMetalMachineState.Member);
        stored.ChangeInProgress.Should().BeNull("the creation is over");
    }

    [Fact]
    public async Task Create_KeepsTheClustersSecretsInTheVaultAndOffTheCommandLine()
    {
        // Arrange
        machines.Waiting("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert — the secrets bundle is what every later configuration is made from.
        string? kept = await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, outcome.ClusterId!.Value, TalosClusterService.SecretsBundleName);
        kept.Should().Be(PretendMachines.SecretsBundle);
        machines.Asked.SelectMany(a => a).Should().NotContain(argument => argument.Contains(PretendMachines.SecretsBundle));
    }

    [Fact]
    public async Task Create_BootstrapsEtcdExactlyOnce_AndOnlyTalksToTheMachineTheOperatorSaw()
    {
        // Arrange
        machines.Waiting("10.0.0.21");

        // Act
        await Build().CreateAsync(tenantId, Request(fingerprint: "console-fp="));

        // Assert
        machines.Asked.Count(a => a.Contains("bootstrap")).Should().Be(1);
        machines.Asked.Single(a => a.Contains("apply-config")).Should().ContainInOrder("--cert-fingerprint", "console-fp=");
        machines.Applied["10.0.0.21"].Should().Be(PretendMachines.ControlPlaneConfig);
    }

    [Fact]
    public async Task Create_OnAMachineThatIsNotWaitingForAConfiguration_IsRefusedAndLeavesNothingBehind()
    {
        // Arrange — the address answers, but it already belongs to something.
        machines.Running("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21").And.Contain("not waiting for a configuration");
        using ApplicationDbContext db = testDb.CreateContext();
        (await db.KubernetesClusters.CountAsync()).Should().Be(0);
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Create_WithAnEvenNumberOfControlPlanes_IsRefused(int controlPlanes)
    {
        // Arrange
        machines.Waiting("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request(controlPlanes));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("one, three or five");
    }

    [Fact]
    public async Task Create_WhenTheMachineNeverComesUp_SaysSoAndMarksTheClusterFailed()
    {
        // Arrange — it takes the configuration and then stays silent.
        machines.Waiting("10.0.0.21");
        machines.NeverComesUp("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert
        outcome.Succeeded.Should().BeFalse();
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.Cluster.ProvisioningStatus.Should().Be(ClusterProvisioningStatus.Failed);
        stored.Machines.Single().State.Should().Be(BareMetalMachineState.Failed);
        stored.Machines.Single().LastError.Should().NotBeNullOrWhiteSpace();
        stored.ChangeInProgress.Should().BeNull("a failed creation must not lock the cluster");
    }

    // ──────── Adding machines ────────

    [Fact]
    public async Task AddControlPlane_ToAHealthyCluster_HandsItTheControlPlaneConfigurationAndNeverBootstrapsAgain()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, fingerprint: null);

        // Assert — a joiner finds etcd by itself; a second bootstrap would start a second cluster.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Applied["10.0.0.22"].Should().Be(PretendMachines.ControlPlaneConfig);
        machines.Asked.Should().NotContain(a => a.Contains("bootstrap"));
        (await Stored(clusterId)).Machines.Should().OnlyContain(m => m.State == BareMetalMachineState.Member).And.HaveCount(2);
    }

    [Fact]
    public async Task AddControlPlane_WhileADeadOneIsStillListed_IsRefusedBeforeAnyMachineIsTouched()
    {
        // Arrange — two control planes, and the second has died.
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.22");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);
        machines.Dies("10.0.0.22");
        machines.Waiting("10.0.0.23");
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.23", BareMetalMachineRole.ControlPlane, null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("Remove it first");
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == "10.0.0.23");
    }

    [Fact]
    public async Task AddControlPlane_WhileAnotherControlPlaneChangeIsRunning_IsRefused()
    {
        // Arrange — somebody else's change began a minute ago.
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.22");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.ChangeInProgress = "adding 10.0.0.29";
            stored.ChangeStartedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("one at a time");
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
    }

    [Fact]
    public async Task AddWorker_HandsItTheWorkerConfiguration()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Applied["10.0.0.31"].Should().Be(PretendMachines.WorkerConfig);
    }

    [Fact]
    public async Task AddMachine_AtAnAddressTheClusterAlreadyHas_IsRefused()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.21", BareMetalMachineRole.Worker, null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("already part of this cluster");
    }

    [Fact]
    public async Task AddMachine_ToAnotherTenantsCluster_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(Guid.NewGuid(), clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not found");
        machines.Asked.Should().BeEmpty();
    }

    // ──────── A snapshot before every control-plane change ────────

    [Fact]
    public async Task AddControlPlane_StoresASealedSnapshotBeforeItTouchesTheNewMachine()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);

        // Assert — the copy was taken from the healthy control plane, before the change began.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        int snapshot = machines.Asked.FindIndex(a => a.Contains("snapshot"));
        int apply = machines.Asked.FindIndex(a => a.Contains("apply-config"));
        snapshot.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(apply);
        machines.Asked[snapshot].Should().ContainInOrder("--nodes", "10.0.0.21");

        // Assert — what was stored is on the chosen link, and is not readable as it lies there.
        (Guid link, string key, byte[] bytes) = store.Objects.Should().ContainSingle().Subject;
        link.Should().Be(storageLinkId);
        key.Should().StartWith($"etcd-snapshots/{clusterId:N}/");
        System.Text.Encoding.Latin1.GetString(bytes).Should().NotContain(PretendMachines.EtcdDatabase);

        // Assert — and it opens again with the key kept in the vault.
        string? keyText = await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, clusterId, TalosClusterService.SnapshotKeyName);
        using MemoryStream opened = new MemoryStream();
        await SnapshotSeal.OpenAsync(new MemoryStream(bytes), opened, Convert.FromBase64String(keyText!));
        System.Text.Encoding.UTF8.GetString(opened.ToArray()).Should().Be(PretendMachines.EtcdDatabase);

        // Assert — and EntKube remembers that it exists and why.
        EtcdSnapshot remembered = (await Build().ListSnapshotsAsync(tenantId, clusterId)).Should().ContainSingle().Subject;
        remembered.Reason.Should().Be("before adding control plane 10.0.0.22");
        remembered.ObjectKey.Should().Be(key);
        remembered.SizeBytes.Should().Be(bytes.Length);
    }

    [Fact]
    public async Task AddControlPlane_ToAClusterWithNowhereToKeepSnapshots_IsRefused()
    {
        // Arrange
        Guid clusterId = await ACluster(withSnapshotDestination: false);
        machines.Waiting("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);

        // Assert — refused, nothing touched, and the cluster is not left marked as changing.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("nowhere to keep snapshots").And.Contain("without a snapshot");
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task AddControlPlane_WhenTheOperatorSaysToGoOnWithoutASnapshot_Proceeds()
    {
        // Arrange
        Guid clusterId = await ACluster(withSnapshotDestination: false);
        machines.Waiting("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(
            tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null, withoutSnapshot: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Should().NotContain(a => a.Contains("snapshot"));
        store.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task AddControlPlane_WhenTheSnapshotCannotBeStored_IsRefusedAndNothingIsTouched()
    {
        // Arrange — the storage is down.
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.22");
        store.FailWith = "bucket unreachable";

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("could not be stored").And.Contain("bucket unreachable");
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
        (await Build().ListSnapshotsAsync(tenantId, clusterId)).Should().BeEmpty("a snapshot that was not stored must not be listed");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task AddWorker_NeedsNoSnapshot()
    {
        // Arrange — a worker holds no seat in etcd, so nothing is at stake.
        Guid clusterId = await ACluster(withSnapshotDestination: false);
        machines.Waiting("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Should().NotContain(a => a.Contains("snapshot"));
    }

    [Fact]
    public async Task RemoveControlPlane_StoresASnapshotBeforeAnySeatIsTakenAway()
    {
        // Arrange
        Guid clusterId = await ACluster();

        foreach (string address in new[] { "10.0.0.22", "10.0.0.23" })
        {
            machines.Waiting(address);
            await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null);
        }

        machines.Dies("10.0.0.23");
        machines.Asked.Clear();
        store.Objects.Clear();
        Guid deadMachine = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        await Build().RemoveMachineAsync(tenantId, clusterId, deadMachine);

        // Assert
        int snapshot = machines.Asked.FindIndex(a => a.Contains("snapshot"));
        int removal = machines.Asked.FindIndex(a => a.Contains("remove-member"));
        snapshot.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(removal);
        store.Objects.Should().ContainSingle();
    }

    [Fact]
    public async Task SetSnapshotDestination_ToALinkThatCannotBeUsed_IsRefused()
    {
        // Arrange
        Guid clusterId = await ACluster(withSnapshotDestination: false);
        store.Unusable = "The storage link chosen for snapshots no longer exists.";

        // Act
        BareMetalOutcome outcome = await Build().SetSnapshotDestinationAsync(tenantId, clusterId, Guid.NewGuid());

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("no longer exists");
        (await Stored(clusterId)).SnapshotStorageLinkId.Should().BeNull();
    }

    // ──────── Restoring from a snapshot ────────

    /// <summary>A cluster of the given size with one stored snapshot; returns the cluster and the snapshot.</summary>
    private async Task<(Guid ClusterId, Guid SnapshotId)> AClusterWithASnapshot(params string[] moreControlPlanes)
    {
        Guid clusterId = await ACluster();

        foreach (string address in moreControlPlanes)
        {
            machines.Waiting(address);
            (await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null)).Succeeded.Should().BeTrue();
        }

        (await Build().TakeSnapshotAsync(tenantId, clusterId)).Succeeded.Should().BeTrue();
        Guid snapshotId = (await Build().ListSnapshotsAsync(tenantId, clusterId, take: 1)).Single().Id;
        machines.Asked.Clear();
        return (clusterId, snapshotId);
    }

    [Fact]
    public async Task Restore_WhileEtcdStillWorks_IsRefused()
    {
        // Arrange — three healthy control planes. A restore would throw away everything
        // written since the snapshot, for nothing.
        (Guid clusterId, Guid snapshotId) = await AClusterWithASnapshot("10.0.0.22", "10.0.0.23");
        machines.Waiting("10.0.0.41");

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.41", null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("still working");
        machines.Asked.Should().NotContain(a => a.Contains("reset") || a.Contains("apply-config") || a.Contains("bootstrap"));
        (await Stored(clusterId)).Machines.Should().HaveCount(3);
    }

    [Fact]
    public async Task Restore_AfterEveryControlPlaneIsLost_RebuildsTheControlPlaneFromTheSnapshotOnAWaitingMachine()
    {
        // Arrange — the only control plane is gone for good; a fresh machine is waiting.
        (Guid clusterId, Guid snapshotId) = await AClusterWithASnapshot();
        machines.Dies("10.0.0.21");
        machines.Waiting("10.0.0.41");

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.41", "console-fp=");

        // Assert — the new machine got the control-plane configuration, pinned to its fingerprint,
        // and etcd was started from the opened snapshot, not empty.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Applied["10.0.0.41"].Should().Be(PretendMachines.ControlPlaneConfig);
        machines.Asked.Single(a => a.Contains("apply-config")).Should().ContainInOrder("--cert-fingerprint", "console-fp=");
        machines.Asked.Single(a => a.Contains("bootstrap")).Should().ContainInOrder("--nodes", "10.0.0.41", "bootstrap", "--recover-from");
        machines.RecoveredFrom.Should().Be(PretendMachines.EtcdDatabase, "the machine must be handed the snapshot itself, not the sealed file");

        // Assert — the lost machine is forgotten, the new one is the control plane, nothing is left marked.
        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Should().ContainSingle().Which.Address.Should().Be("10.0.0.41");
        stored.Machines.Single().State.Should().Be(BareMetalMachineState.Member);
        stored.ChangeInProgress.Should().BeNull();
        outcome.Message.Should().Contain("written after").And.Contain("10.0.0.21");
    }

    [Fact]
    public async Task Restore_WithASurvivorThatCannotFormAMajority_WipesItBeforeEtcdIsStartedAgain()
    {
        // Arrange — two of three are gone. The survivor's etcd still holds the old membership,
        // and a restored cluster must not meet a machine that remembers a different one.
        (Guid clusterId, Guid snapshotId) = await AClusterWithASnapshot("10.0.0.22", "10.0.0.23");
        machines.Dies("10.0.0.22");
        machines.Dies("10.0.0.23");

        // Act — restore onto the survivor itself.
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.21", null);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        int wipe = machines.Asked.FindIndex(a => a.Contains("reset") && a.Contains("10.0.0.21"));
        int start = machines.Asked.FindIndex(a => a.Contains("bootstrap"));
        wipe.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(start);
        machines.Asked[wipe].Should().Contain("--graceful=false");
        (await Stored(clusterId)).Machines.Should().ContainSingle().Which.Address.Should().Be("10.0.0.21");
    }

    [Fact]
    public async Task Restore_FromASnapshotThatDoesNotOpen_IsRefusedBeforeAnyMachineIsWiped()
    {
        // Arrange — the stored file has been damaged. Finding that out after the survivors
        // were wiped would leave nothing to go back to.
        (Guid clusterId, Guid snapshotId) = await AClusterWithASnapshot("10.0.0.22", "10.0.0.23");
        machines.Dies("10.0.0.22");
        machines.Dies("10.0.0.23");
        (_, _, byte[] bytes) = store.Objects.Last();
        bytes[bytes.Length / 2] ^= 0x01;

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.21", null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("could not be opened");
        machines.Asked.Should().NotContain(a => a.Contains("reset") || a.Contains("bootstrap"));
        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Should().HaveCount(3);
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task Restore_WhenTheNewMachineIsNotWaiting_IsRefusedBeforeAnyMachineIsWiped()
    {
        // Arrange
        (Guid clusterId, Guid snapshotId) = await AClusterWithASnapshot("10.0.0.22", "10.0.0.23");
        machines.Dies("10.0.0.22");
        machines.Dies("10.0.0.23");

        // Act — 10.0.0.41 was never booted.
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.41", null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not waiting for a configuration");
        machines.Asked.Should().NotContain(a => a.Contains("reset"));
    }

    [Fact]
    public async Task Restore_WithAnotherClustersSnapshot_IsRefused()
    {
        // Arrange
        (Guid clusterId, _) = await AClusterWithASnapshot();
        machines.Dies("10.0.0.21");
        machines.Waiting("10.0.0.41");

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, Guid.NewGuid(), "10.0.0.41", null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not a snapshot of this cluster");
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
    }

    // ──────── Removing machines ────────

    [Fact]
    public async Task RemoveControlPlane_ThatHasDied_TakesItsSeatAwayThroughAHealthyOne()
    {
        // Arrange — three control planes, the third is gone for good.
        Guid clusterId = await ACluster();

        foreach (string address in new[] { "10.0.0.22", "10.0.0.23" })
        {
            machines.Waiting(address);
            (await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null)).Succeeded.Should().BeTrue();
        }

        machines.Dies("10.0.0.23");
        machines.Asked.Clear();
        Guid deadMachine = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, deadMachine);

        // Assert — nothing is asked of the dead machine; a living one is told to drop its seat.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        IReadOnlyList<string> removal = machines.Asked.Single(a => a.Contains("remove-member"));
        removal.Should().Contain(PretendMachines.MemberIdOf("10.0.0.23"));
        removal.Should().ContainInOrder("--nodes", "10.0.0.21");
        machines.Asked.Should().NotContain(a => a.Contains("reset"));
        (await Stored(clusterId)).Machines.Should().HaveCount(2);
    }

    [Fact]
    public async Task RemoveControlPlane_ThatIsHealthyWhileAnotherIsDead_IsRefusedAndNothingIsAsked()
    {
        // Arrange
        Guid clusterId = await ACluster();

        foreach (string address in new[] { "10.0.0.22", "10.0.0.23" })
        {
            machines.Waiting(address);
            await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null);
        }

        machines.Dies("10.0.0.23");
        machines.Asked.Clear();
        Guid healthyMachine = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.22").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, healthyMachine);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("1 of 2");
        machines.Asked.Should().NotContain(a => a.Contains("reset") || a.Contains("remove-member"));
        (await Stored(clusterId)).Machines.Should().HaveCount(3);
    }

    [Fact]
    public async Task RemoveControlPlane_ThatIsHealthy_LeavesEtcdFirstAndIsWipedOnlyOnceItsSeatIsGone()
    {
        // Arrange — three healthy control planes. The one that leaves stays listed in etcd for
        // a moment after it was asked to go. On a real machine a reset alone stopped etcd
        // without giving up the seat, so EntKube asks for the seat first and checks.
        Guid clusterId = await ACluster();

        foreach (string address in new[] { "10.0.0.22", "10.0.0.23" })
        {
            machines.Waiting(address);
            await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null);
        }

        machines.SeatLingersAfterLeave = 1;
        machines.Asked.Clear();
        Guid leaving = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, leaving);

        // Assert — EntKube looked again after the reset, and says what two control planes cost.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("cannot lose");
        int leave = machines.Asked.FindIndex(a => a.Contains("leave"));
        int reset = machines.Asked.FindIndex(a => a.Contains("reset"));
        leave.Should().BeGreaterThanOrEqualTo(0);
        machines.Asked[leave].Should().ContainInOrder("--nodes", "10.0.0.23");
        machines.Asked.Skip(leave + 1).Take(reset - leave - 1).Count(a => a.Contains("members")).Should().BeGreaterThanOrEqualTo(2, "the seat is looked for until it is gone, before the wipe");
        machines.Asked[reset].Should().Contain("--graceful=false", "the machine has already left etcd; the wipe must not try to leave again");
        (await Stored(clusterId)).Machines.Should().HaveCount(2);
    }

    [Fact]
    public async Task RemoveControlPlane_WhoseSeatNeverGoes_IsKeptAndMarkedFailed()
    {
        // Arrange
        Guid clusterId = await ACluster();

        foreach (string address in new[] { "10.0.0.22", "10.0.0.23" })
        {
            machines.Waiting(address);
            await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null);
        }

        machines.SeatLingersAfterLeave = int.MaxValue;
        Guid leaving = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, leaving);

        // Assert — forgetting a machine that still holds a seat would hide a member of etcd.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("still holds its seat");
        machines.Asked.Should().NotContain(a => a.Contains("reset"), "a machine that still holds a seat is not wiped");
        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Single(m => m.Address == "10.0.0.23").State.Should().Be(BareMetalMachineState.Failed);
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RemoveWorker_WipesTheMachineAndForgetsIt()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.31");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);
        machines.Asked.Clear();
        Guid worker = (await Stored(clusterId)).Machines.Single(m => m.Role == BareMetalMachineRole.Worker).Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, worker);

        // Assert — a graceful reset drains the node before it wipes the machine.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Single(a => a.Contains("reset")).Should().ContainInOrder("--nodes", "10.0.0.31").And.Contain("--graceful=true");
        (await Stored(clusterId)).Machines.Should().ContainSingle();
    }

    /// <summary>
    /// A rack of pretend Talos machines. It answers the commands the service issues and
    /// remembers them, so a test can say what was asked, of whom, and in what order.
    /// </summary>
    private sealed class PretendMachines
    {
        public const string SecretsBundle = "cluster:\n  secret: s3cr3t-bundle-content\n";
        public const string ControlPlaneConfig = "machine:\n  type: controlplane\n";
        public const string WorkerConfig = "machine:\n  type: worker\n";
        public const string EtcdDatabase = "etcd-database-with-every-secret-in-the-cluster";

        private const string Kubeconfig = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: rack-one
              cluster:
                server: https://10.0.0.10:6443
            contexts:
            - name: admin@rack-one
              context:
                cluster: rack-one
                user: admin@rack-one
            current-context: admin@rack-one
            users:
            - name: admin@rack-one
              user:
                token: t
            """;

        private readonly Dictionary<string, string> stage = [];
        private readonly HashSet<string> silentAfterApply = [];
        private readonly HashSet<string> dead = [];
        private readonly List<string> etcd = [];

        public List<IReadOnlyList<string>> Asked { get; } = [];

        /// <summary>How many more times etcd still lists a machine after it was asked to leave.</summary>
        public int SeatLingersAfterLeave { get; set; }

        private string? lingering;

        public Dictionary<string, string> Applied { get; } = [];

        /// <summary>The content of the file etcd was last started from, when it was started from one.</summary>
        public string? RecoveredFrom { get; private set; }

        public void Waiting(string address) => stage[address] = "maintenance";

        public void Running(string address) => stage[address] = "running";

        public void NeverComesUp(string address) => silentAfterApply.Add(address);

        public void Dies(string address) => dead.Add(address);

        public static string MemberIdOf(string address) => $"id{address.Replace(".", "")}";

        public async Task<TalosCommandResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            Asked.Add(arguments);
            string After(string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];

            if (arguments.Contains("secrets"))
            {
                await File.WriteAllTextAsync(After("--output-file"), SecretsBundle, ct);
                return Ok();
            }

            if (arguments.Contains("config") && arguments.Contains("gen"))
            {
                string directory = After("--output");
                await File.WriteAllTextAsync(Path.Combine(directory, "controlplane.yaml"), ControlPlaneConfig, ct);
                await File.WriteAllTextAsync(Path.Combine(directory, "worker.yaml"), WorkerConfig, ct);
                await File.WriteAllTextAsync(Path.Combine(directory, "talosconfig"), "context: rack-one\n", ct);
                return Ok();
            }

            string node = After("--nodes");

            if (dead.Contains(node) && !arguments.Contains("status"))
            {
                return new TalosCommandResult(1, "", "rpc error: code = Unavailable desc = connection refused");
            }

            if (arguments.Contains("machinestatus"))
            {
                bool insecure = arguments.Contains("--insecure");
                string current = stage.GetValueOrDefault(node, "");

                // A machine with a configuration no longer answers the open maintenance service,
                // and one without a configuration does not accept the cluster's credentials.

                if (current == "" || insecure != (current == "maintenance") || (silentAfterApply.Contains(node) && !insecure))
                {
                    return new TalosCommandResult(1, "", "rpc error: code = Unavailable");
                }

                return Ok($$"""{ "node": "{{node}}", "spec": { "stage": "{{current}}", "status": { "ready": true, "unmetConditions": [] } } }""");
            }

            if (arguments.Contains("apply-config"))
            {
                Applied[node] = await File.ReadAllTextAsync(After("--file"), ct);
                stage[node] = "running";

                if (Applied[node] == ControlPlaneConfig && etcd.Count > 0)
                {
                    etcd.Add(node);
                }

                return Ok();
            }

            if (arguments.Contains("bootstrap"))
            {
                if (arguments.Contains("--recover-from"))
                {
                    // A restore starts a new etcd with one member, whoever was listed before.
                    RecoveredFrom = await File.ReadAllTextAsync(After("--recover-from"), ct);
                    etcd.Clear();
                }

                etcd.Add(node);
                return Ok();
            }

            if (arguments.Contains("kubeconfig"))
            {
                await File.WriteAllTextAsync(arguments[arguments.ToList().IndexOf("kubeconfig") + 1], Kubeconfig, ct);
                return Ok();
            }

            if (arguments.Contains("snapshot"))
            {
                await File.WriteAllTextAsync(arguments[^1], EtcdDatabase, ct);
                return Ok();
            }

            if (arguments.Contains("members"))
            {
                if (lingering is not null && SeatLingersAfterLeave-- <= 0)
                {
                    etcd.Remove(lingering);
                    lingering = null;
                }

                string rows = string.Join("\n", etcd.Select(a =>
                    $"{node,-10} {MemberIdOf(a),-18} {"m" + a.Split('.')[3],-10} {"https://" + a + ":2380",-23} {"https://" + a + ":2379",-23} false"));
                return Ok($"{"NODE",-10} {"ID",-18} {"HOSTNAME",-10} {"PEER URLS",-23} {"CLIENT URLS",-23} LEARNER\n{rows}");
            }

            if (arguments.Contains("status"))
            {
                string rows = string.Join("\n", node.Split(',').Where(a => !dead.Contains(a) && etcd.Contains(a)).Select(a =>
                    $"{a,-10} {MemberIdOf(a),-18} {MemberIdOf(etcd[0]),-18} "));
                return Ok($"{"NODE",-10} {"MEMBER",-18} {"LEADER",-18} ERRORS\n{rows}");
            }

            if (arguments.Contains("remove-member"))
            {
                etcd.RemoveAll(a => MemberIdOf(a) == arguments[^1]);
                return Ok();
            }

            if (arguments.Contains("leave"))
            {
                if (SeatLingersAfterLeave > 0 && etcd.Contains(node))
                {
                    lingering = node;
                }
                else
                {
                    etcd.Remove(node);
                }

                return Ok();
            }

            if (arguments.Contains("reset"))
            {
                // As seen on a real machine: a graceful reset stops etcd but does not give up
                // the seat. A forced one wipes the machine's own copy of etcd.

                if (arguments.Contains("--graceful=false"))
                {
                    Applied.Remove(node);
                }

                stage[node] = "maintenance";
                return Ok();
            }

            return new TalosCommandResult(1, "", $"the pretend machines do not know: {string.Join(' ', arguments)}");
        }

        private static TalosCommandResult Ok(string output = "") => new TalosCommandResult(0, output, "");
    }
}

/// <summary>A snapshot store that keeps what it is given in memory, and can be told to fail.</summary>
internal sealed class InMemorySnapshotStore : ISnapshotStore
{
    public List<(Guid Link, string Key, byte[] Bytes)> Objects { get; } = [];

    /// <summary>When set, every store attempt fails with this message.</summary>
    public string? FailWith { get; set; }

    /// <summary>When set, every link is reported as unusable for this reason.</summary>
    public string? Unusable { get; set; }

    public Task<string?> WhyUnavailableAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default) =>
        Task.FromResult(Unusable);

    public async Task<bool> GetAsync(Guid tenantId, Guid storageLinkId, string key, string filePath, CancellationToken ct = default)
    {
        int found = Objects.FindIndex(o => o.Link == storageLinkId && o.Key == key);

        if (found < 0)
        {
            return false;
        }

        await File.WriteAllBytesAsync(filePath, Objects[found].Bytes, ct);
        return true;
    }

    public async Task PutAsync(Guid tenantId, Guid storageLinkId, string key, string filePath, CancellationToken ct = default)
    {
        if (FailWith is not null)
        {
            throw new InvalidOperationException(FailWith);
        }

        Objects.Add((storageLinkId, key, await File.ReadAllBytesAsync(filePath, ct)));
    }
}
