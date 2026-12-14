using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
public partial class TalosClusterServiceTests : IDisposable
{
    private static readonly byte[] RootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(RootKey);
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly PretendMachines machines = new();
    private readonly InMemorySnapshotStore store = new();
    private readonly Guid storageLinkId = Guid.NewGuid();
    private readonly List<string> nodesForgotten = [];
    private string? nodeCannotBeForgotten;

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
        new TalosClusterService(testDb.Factory, testDb.CreateVaultService(), machines.RunAsync, store, ForgetNode, EmptyNode, ReopenNode,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

    // What Kubernetes is asked to do with a machine's node around a restart, and what the
    // machines had been told by then: that is how a test sees the order things happened in.

    private readonly List<(string Address, int RestartsByThen)> nodesEmptied = [];
    private readonly List<(string Address, int RestartsByThen)> nodesReopened = [];
    private NodeEmptied nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: false, Problem: null);
    private string? nodeCannotBeReopened;

    private Task<NodeEmptied> EmptyNode(Guid tenant, Guid cluster, string address, CancellationToken ct)
    {
        nodesEmptied.Add((address, machines.Restarts.Count));
        return Task.FromResult(nodeEmptiedAnswer);
    }

    private Action<string>? onNodeReopened;

    private Task<string?> ReopenNode(Guid tenant, Guid cluster, string address, CancellationToken ct)
    {
        onNodeReopened?.Invoke(address);
        nodesReopened.Add((address, machines.Restarts.Count));
        return Task.FromResult(nodeCannotBeReopened);
    }

    private Task<string?> ForgetNode(Guid tenant, Guid cluster, string address, CancellationToken ct)
    {
        nodesForgotten.Add(address);
        return Task.FromResult(nodeCannotBeForgotten);
    }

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
    public async Task Create_ForASmallCluster_LetsControlPlanesRunWorkloadsAndInstallsFromTheOperatorsImage()
    {
        // Arrange
        machines.Waiting("10.0.0.21");
        NewTalosCluster request = Request() with
        {
            WorkloadsOnControlPlanes = true,
            InstallImage = "factory.talos.dev/metal-installer/abc123:v1.14.7"
        };

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, request);

        // Assert — both choices are remembered, because every machine added later gets a
        // configuration generated again from what is stored.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.WorkloadsOnControlPlanes.Should().BeTrue();
        stored.InstallImage.Should().Be("factory.talos.dev/metal-installer/abc123:v1.14.7");

        IReadOnlyList<string> generated = machines.Asked.First(a => a.Contains("gen") && a.Contains("config"));
        generated.Should().ContainInOrder("--install-image", "factory.talos.dev/metal-installer/abc123:v1.14.7");
        generated.Should().ContainInOrder("--config-patch-control-plane", TalosCommands.ControlPlanesRunWorkloadsPatch);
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

    [Fact]
    public async Task Create_WithARegistryMirrorThatNamesNoRegistry_IsRefused()
    {
        // Arrange — "registry=address" is what talosctl takes; a bare address would fail later, half way.
        machines.Waiting("10.0.0.21");
        NewTalosCluster request = Request() with { RegistryMirrors = ["https://cache.example.com/docker.io"] };

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, request);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("registry=address");
        machines.Asked.Should().BeEmpty();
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

    // ──────── Snapshots on a schedule, and how long they are kept ────────

    private EtcdSnapshotSchedule Schedule() =>
        new EtcdSnapshotSchedule(testDb.Factory, new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling()), store, NullLogger<EtcdSnapshotSchedule>.Instance);

    private BareMetalEssentialsInstaller Essentials() =>
        new BareMetalEssentialsInstaller(testDb.Factory, new ClusterBlueprintService(testDb.Factory));

    [Fact]
    public async Task Create_WithReplicatedVolumes_InstallsTheMachinesFromAnImageThatCanCarryThem()
    {
        // Arrange — the operator chose replicated volumes and said nothing about an image.
        machines.Waiting("10.0.0.21");
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());
        NewTalosCluster request = Request() with { Volumes = BareMetalStorage.Replicated };

        // Act
        BareMetalOutcome outcome = await door.CreateAsync(tenantId, request);

        // Assert — stock Talos has no iSCSI, so EntKube picks the image that has, and mounts the
        // volumes' directory into the kubelet. The operator did not have to know either.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.InstallImage.Should().Be(BareMetalPlan.TalosImageForReplicatedVolumes);
        stored.Volumes.Should().Be(BareMetalStorage.Replicated);

        IReadOnlyList<string> generated = machines.Asked.First(a => a.Contains("gen") && a.Contains("config"));
        generated.Should().ContainInOrder("--install-image", BareMetalPlan.TalosImageForReplicatedVolumes);
        generated.Should().ContainInOrder("--config-patch", TalosCommands.ReplicatedVolumesPatch);
    }

    [Fact]
    public async Task Create_WithReplicatedVolumes_KeepsAnImageTheOperatorChose()
    {
        // A closed site cannot reach the image factory and builds its own image with the same
        // extensions. What the operator typed is what the machines are installed from.
        machines.Waiting("10.0.0.21");
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());
        NewTalosCluster request = Request() with { Volumes = BareMetalStorage.Replicated, InstallImage = "registry.internal/talos/installer:v1.14.7" };

        BareMetalOutcome outcome = await door.CreateAsync(tenantId, request);

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        (await Stored(outcome.ClusterId!.Value)).InstallImage.Should().Be("registry.internal/talos/installer:v1.14.7");
    }

    [Fact]
    public async Task Create_WithLocalVolumes_UsesTheStockImageAndMountsNothing()
    {
        machines.Waiting("10.0.0.21");
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        BareMetalOutcome outcome = await door.CreateAsync(tenantId, Request() with { Volumes = BareMetalStorage.LocalVolumes });

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        (await Stored(outcome.ClusterId!.Value)).InstallImage.Should().BeNull();
        machines.Asked.First(a => a.Contains("gen") && a.Contains("config")).Should().NotContain("--config-patch");
    }

    // ──────── The shared API address ────────

    private const string SharedPatchOn = """{"apiVersion":"v1alpha1","kind":"Layer2VIPConfig","name":"10.0.0.10","link":""";

    [Fact]
    public async Task Create_WithASharedApiAddress_TellsTheFirstControlPlaneWhichOfItsCardsAnswersOnIt()
    {
        // Arrange — the operator set 10.0.0.10 aside for the cluster. This machine holds its
        // own address on a card called eno1.
        machines.Waiting("10.0.0.21", card: "eno1");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true });

        // Assert — the machine is told to answer on the shared address, on that card.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Patches["10.0.0.21"].Should().ContainSingle().Which.Should().Be(SharedPatchOn + "\"eno1\"}");
        (await Stored(outcome.ClusterId!.Value)).SharedApiAddress.Should().BeTrue();

        // And EntKube goes on talking to the machine at its own address, never the shared one:
        // that address only exists while etcd works, which is exactly when it is not needed.
        machines.Asked.Where(a => a.Contains("--nodes")).Should().OnlyContain(a => !a.Contains("10.0.0.10"));
    }

    [Fact]
    public async Task Create_WithoutASharedApiAddress_AsksNoMachineAboutItsCardsAndAddsNothing()
    {
        machines.Waiting("10.0.0.21");

        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Patches["10.0.0.21"].Should().BeEmpty();
        machines.Asked.Should().NotContain(a => a.Contains("addresses"));
        (await Stored(outcome.ClusterId!.Value)).SharedApiAddress.Should().BeFalse();
    }

    [Theory]
    [InlineData("https://10.0.0.21:6443", "first machine's own")]
    [InlineData("https://api.rack.example:6443", "IPv4 address")]
    [InlineData("https://10.0.0.10:8443", "port 6443")]
    public async Task Create_WithASharedApiAddressTheControlPlanesCannotShare_IsRefusedBeforeAnyMachineIsTouched(string endpoint, string because)
    {
        // Arrange
        machines.Waiting("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request() with { Endpoint = endpoint, SharedApiAddress = true });

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain(because);
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_WithASharedApiAddress_OnAMachineThatDoesNotListItsOwnAddress_FailsAndSaysWhy()
    {
        // Arrange — EntKube reaches the machine through an address that is not the machine's
        // own, so there is no card to point at.
        machines.Waiting("10.0.0.21", card: null);

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true });

        // Assert — nothing was handed to the machine, and the operator is told what is in the way.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("which of its network cards").And.Contain("10.0.0.10");
        machines.Asked.Should().NotContain(a => a.Contains("apply-config"));
    }

    [Fact]
    public async Task AddMachine_ToAClusterWithASharedApiAddress_TellsControlPlanesToAnswerOnItAndWorkersNothing()
    {
        // Arrange
        machines.Waiting("10.0.0.21");
        BareMetalOutcome created = await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true });
        Guid clusterId = created.ClusterId!.Value;
        (await Build().SetSnapshotDestinationAsync(tenantId, clusterId, storageLinkId)).Succeeded.Should().BeTrue();
        machines.Waiting("10.0.0.22", card: "bond0");
        machines.Waiting("10.0.0.31", card: "eno1");

        // Act
        BareMetalOutcome controlPlane = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);
        BareMetalOutcome worker = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);

        // Assert — every control plane helps hold the address, each on its own card. A worker
        // never does: it could not serve the API if it won the address.
        controlPlane.Succeeded.Should().BeTrue(controlPlane.Message);
        worker.Succeeded.Should().BeTrue(worker.Message);
        machines.Patches["10.0.0.22"].Should().ContainSingle().Which.Should().Be(SharedPatchOn + "\"bond0\"}");
        machines.Patches["10.0.0.31"].Should().BeEmpty();
    }

    [Fact]
    public async Task AddMachine_AtTheSharedApiAddressItself_IsRefused()
    {
        // Arrange
        machines.Waiting("10.0.0.21");
        Guid clusterId = (await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true })).ClusterId!.Value;
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.10", BareMetalMachineRole.Worker, null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("address of its own");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Restore_OfAClusterWithASharedApiAddress_TellsTheRebuiltControlPlaneToAnswerOnItAgain()
    {
        // Arrange — a cluster with a shared address loses its only control plane.
        machines.Waiting("10.0.0.21");
        Guid clusterId = (await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true })).ClusterId!.Value;
        (await Build().SetSnapshotDestinationAsync(tenantId, clusterId, storageLinkId)).Succeeded.Should().BeTrue();
        (await Build().TakeSnapshotAsync(tenantId, clusterId)).Succeeded.Should().BeTrue();
        Guid snapshotId = (await Build().ListSnapshotsAsync(tenantId, clusterId, take: 1)).Single().Id;
        machines.Dies("10.0.0.21");
        machines.Waiting("10.0.0.41", card: "eno2");

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.41", null);

        // Assert — without this the cluster would come back with nobody at its front door.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Patches["10.0.0.41"].Should().ContainSingle().Which.Should().Be(SharedPatchOn + "\"eno2\"}");
    }

    [Fact]
    public async Task Create_WithASharedApiAddressSomethingAlreadyAnswersAt_IsRefusedBeforeAnyMachineIsTouched()
    {
        // Arrange — the address the operator typed is their own load balancer's.
        machines.Waiting("10.0.0.21");
        List<string> knockedAt = [];
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling(), (host, port, _) =>
        {
            knockedAt.Add($"{host}:{port}");
            return Task.FromResult(true);
        });

        // Act
        BareMetalOutcome outcome = await door.CreateAsync(tenantId, Request() with { SharedApiAddress = true });

        // Assert — two things announcing one address would take turns being reached.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("already answers at 10.0.0.10");
        knockedAt.Should().Equal("10.0.0.10:6443");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_WithASharedApiAddressNobodyAnswersAt_GoesAhead_AndAnAddressThatIsNotSharedIsNeverKnockedAt()
    {
        // Arrange
        machines.Waiting("10.0.0.21");
        machines.Waiting("10.0.0.51");
        int knocks = 0;
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling(), (_, _, _) =>
        {
            knocks++;
            return Task.FromResult(false);
        });

        // Act
        BareMetalOutcome shared = await door.CreateAsync(tenantId, Request() with { SharedApiAddress = true });
        BareMetalOutcome provided = await door.CreateAsync(tenantId, Request(address: "10.0.0.51") with { Name = "rack-two", Endpoint = "https://10.0.0.11:6443" });

        // Assert — a load balancer of the site's own is supposed to answer already.
        shared.Succeeded.Should().BeTrue(shared.Message);
        provided.Succeeded.Should().BeTrue(provided.Message);
        knocks.Should().Be(1);
    }

    /// <summary>The kubeadm side of the shared door. These tests are about Talos clusters, so it is never asked.</summary>
    private KubeadmClusterService NoKubeadm() =>
        new KubeadmClusterService(testDb.Factory, testDb.CreateVaultService(), new SilentMachines(), store,
            (_, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<KubeadmClusterService>.Instance, TalosPacing.Immediate);

    /// <summary>Write down a snapshot taken some time ago, with its object in the store.</summary>
    private async Task ASnapshotFrom(Guid clusterId, TimeSpan ago)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        Guid bareMetalId = (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Id;
        string key = $"etcd-snapshots/{clusterId:N}/{Guid.NewGuid():N}.sealed";

        db.EtcdSnapshots.Add(new EtcdSnapshot
        {
            Id = Guid.NewGuid(), BareMetalClusterId = bareMetalId, TakenAt = DateTime.UtcNow - ago,
            Reason = "scheduled", StorageLinkId = storageLinkId, ObjectKey = key, SizeBytes = 3,
        });

        await db.SaveChangesAsync();
        store.Objects.Add((storageLinkId, key, [1, 2, 3]));
    }

    [Fact]
    public async Task Schedule_TakesASnapshotOfAClusterThatHasNone()
    {
        // Arrange — a cluster nobody is changing still needs a recent copy.
        Guid clusterId = await ACluster();

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert
        EtcdSnapshot taken = (await Build().ListSnapshotsAsync(tenantId, clusterId)).Should().ContainSingle().Subject;
        taken.Reason.Should().Be("scheduled");
        store.Objects.Should().ContainSingle();
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(61, 1)]
    public async Task Schedule_TakesAnotherOnlyOnceTheNewestIsAnHourOld(int minutesAgo, int expectedNew)
    {
        // Arrange
        Guid clusterId = await ACluster();
        await ASnapshotFrom(clusterId, TimeSpan.FromMinutes(minutesAgo));

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert
        (await Build().ListSnapshotsAsync(tenantId, clusterId)).Should().HaveCount(1 + expectedNew);
    }

    [Fact]
    public async Task Schedule_LeavesAClusterWithNowhereToKeepSnapshotsAlone()
    {
        // Arrange — the advisor reports such a cluster; the schedule cannot do anything for it.
        Guid clusterId = await ACluster(withSnapshotDestination: false);

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert
        machines.Asked.Should().BeEmpty();
        (await Build().ListSnapshotsAsync(tenantId, clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Schedule_RemovesSnapshotsOlderThanAWeek_ButNeverTheThreeNewest()
    {
        // Arrange — five snapshots; three are older than a week. The newest of those three is
        // still among the three newest overall, so it stays.
        Guid clusterId = await ACluster();

        foreach (double daysAgo in new[] { 10, 9, 8, 1, 0.01 })
        {
            await ASnapshotFrom(clusterId, TimeSpan.FromDays(daysAgo));
        }

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert — the two oldest are gone from the storage and from the list.
        IReadOnlyList<EtcdSnapshot> kept = await Build().ListSnapshotsAsync(tenantId, clusterId);
        kept.Should().HaveCount(3);
        kept.Min(s => s.TakenAt).Should().BeCloseTo(DateTime.UtcNow.AddDays(-8), TimeSpan.FromMinutes(1));
        store.Objects.Select(o => o.Key).Should().BeEquivalentTo(kept.Select(s => s.ObjectKey));
    }

    [Fact]
    public void Retention_KeepsEverythingWhenThereAreOnlyThree_HoweverOld()
    {
        // Arrange — a cluster whose schedule stopped a month ago still keeps what it has.
        List<EtcdSnapshot> old = Enumerable.Range(30, 3)
            .Select(days => new EtcdSnapshot { Id = Guid.NewGuid(), TakenAt = DateTime.UtcNow.AddDays(-days), Reason = "scheduled", ObjectKey = $"k{days}" })
            .ToList();

        // Act / Assert
        SnapshotRetention.Expired(old, DateTime.UtcNow, TimeSpan.FromDays(7)).Should().BeEmpty();
    }

    [Fact]
    public async Task TakeSnapshot_WhileAControlPlaneChangeIsRunning_IsRefused()
    {
        // Arrange — a copy taken in the middle of a membership change describes neither state.
        Guid clusterId = await ACluster();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.ChangeInProgress = "adding 10.0.0.29";
            stored.ChangeStartedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().TakeSnapshotAsync(tenantId, clusterId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("one at a time");
        machines.Asked.Should().NotContain(a => a.Contains("snapshot"));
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

    [Fact]
    public async Task RemoveWorker_AlsoTakesItsNodeOutOfKubernetes()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.31");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);
        Guid worker = (await Stored(clusterId)).Machines.Single(m => m.Role == BareMetalMachineRole.Worker).Id;

        // Act
        await Build().RemoveMachineAsync(tenantId, clusterId, worker);

        // Assert — otherwise Kubernetes keeps listing a machine that is gone, as NotReady, for good.
        nodesForgotten.Should().Equal("10.0.0.31");
    }

    [Fact]
    public async Task RemoveWorker_WhoseNodeCannotBeTakenOut_StillSucceedsAndSaysSo()
    {
        // Arrange — the machine is wiped either way; the leftover is the operator's to clear.
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.31");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);
        Guid worker = (await Stored(clusterId)).Machines.Single(m => m.Role == BareMetalMachineRole.Worker).Id;
        nodeCannotBeForgotten = "the API server did not answer";

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, worker);

        // Assert
        outcome.Succeeded.Should().BeTrue();
        outcome.Message.Should().Contain("still listed in Kubernetes").And.Contain("the API server did not answer");
    }

    // ──────── EntKube's own kubeconfig, which lasts a year ────────

    private TalosKubeconfigSchedule KubeconfigSchedule() =>
        new TalosKubeconfigSchedule(testDb.Factory, Build(), NullLogger<TalosKubeconfigSchedule>.Instance);

    /// <summary>The kubeconfig EntKube holds for the cluster right now, as the vault has it.</summary>
    private async Task<KubeconfigBundle> OurKubeconfig(Guid clusterId)
    {
        BareMetalCluster stored = await Stored(clusterId);
        KubeconfigBundle? ours = await testDb.CreateVaultService().GetKubeconfigBundleByIdAsync(tenantId, stored.Cluster.KubeconfigSecretId!.Value);
        return ours!;
    }

    private async Task AControlPlaneMore(Guid clusterId, string address)
    {
        machines.Waiting(address);
        BareMetalOutcome added = await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, fingerprint: null);
        added.Succeeded.Should().BeTrue(added.Message);
        machines.Asked.Clear();
    }

    [Fact]
    public async Task Create_WritesDownWhenItsKubeconfigRunsOut()
    {
        // Arrange & Act
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Assert — so the advisor's warning about credentials that run out covers this one.
        (await OurKubeconfig(clusterId)).ExpiresAt.Should().Be(PretendMachines.BornWith);
    }

    [Fact]
    public async Task RenewKubeconfig_FetchesANewOneAndKeepsItInTheVault()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;
        DateTime now = PretendMachines.BornWith.AddDays(-50);

        // Act
        BareMetalOutcome outcome = await Build().RenewKubeconfigAsync(tenantId, clusterId, now);

        // Assert — the vault holds the new one, and the cluster's row says when that runs out.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("10.0.0.21").And.Contain(PretendMachines.RenewedUntil.ToString("yyyy-MM-dd"));
        KubeconfigBundle ours = await OurKubeconfig(clusterId);
        CertificateWatch.KubeconfigRunsOut(ours.ConfigYaml).Should().Be(PretendMachines.RenewedUntil);
        ours.ExpiresAt.Should().Be(PretendMachines.RenewedUntil);
        ours.ApiServerUrl.Should().Be("https://10.0.0.10:6443");
        BareMetalCluster stored = await Stored(clusterId);
        stored.CertificatesExpireAt.Should().Be(PretendMachines.RenewedUntil);
        stored.CertificatesCheckedAt.Should().Be(now);
    }

    [Fact]
    public async Task RenewKubeconfig_ChangesNothingOnAnyMachine()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;

        // Act
        await Build().RenewKubeconfigAsync(tenantId, clusterId, PretendMachines.BornWith.AddDays(-50));

        // Assert — one question to one control plane, and the configuration made to ask it with.
        machines.Asked.Where(a => !a.Contains("gen")).Should().ContainSingle().Which.Should().Contain("kubeconfig");
    }

    [Fact]
    public async Task RenewKubeconfig_WhenAControlPlaneDoesNotAnswer_AsksTheNext()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        machines.Dies("10.0.0.21");
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;

        // Act
        BareMetalOutcome outcome = await Build().RenewKubeconfigAsync(tenantId, clusterId, PretendMachines.BornWith.AddDays(-50));

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("10.0.0.22");
        CertificateWatch.KubeconfigRunsOut((await OurKubeconfig(clusterId)).ConfigYaml).Should().Be(PretendMachines.RenewedUntil);
    }

    [Fact]
    public async Task RenewKubeconfig_WhenNoControlPlaneAnswers_KeepsTheOneItHasAndNamesTheMachines()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.Dies("10.0.0.21");
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;

        // Act
        BareMetalOutcome outcome = await Build().RenewKubeconfigAsync(tenantId, clusterId, PretendMachines.BornWith.AddDays(-50));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21").And.Contain("connection refused");
        CertificateWatch.KubeconfigRunsOut((await OurKubeconfig(clusterId)).ConfigYaml).Should().Be(PretendMachines.BornWith);
        (await Stored(clusterId)).CertificatesExpireAt.Should().BeNull("nothing new was learnt");
    }

    [Fact]
    public async Task RenewKubeconfig_WhenWhatAMachineHandsOutRunsOutNoLater_KeepsTheOneItHas()
    {
        // Arrange — a machine whose clock is far behind makes certificates that are already old.
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.BornWith.AddDays(-5);

        // Act
        BareMetalOutcome outcome = await Build().RenewKubeconfigAsync(tenantId, clusterId, PretendMachines.BornWith.AddDays(-50));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21").And.Contain("no later than the one EntKube holds");
        CertificateWatch.KubeconfigRunsOut((await OurKubeconfig(clusterId)).ConfigYaml).Should().Be(PretendMachines.BornWith);
    }

    [Fact]
    public async Task RenewKubeconfig_OfAnotherTenantsCluster_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;

        // Act
        BareMetalOutcome outcome = await Build().RenewKubeconfigAsync(Guid.NewGuid(), clusterId, PretendMachines.BornWith.AddDays(-50));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Be("Bare-metal cluster not found.");
        machines.Asked.Should().BeEmpty();
        CertificateWatch.KubeconfigRunsOut((await OurKubeconfig(clusterId)).ConfigYaml).Should().Be(PretendMachines.BornWith);
    }

    [Fact]
    public async Task TheSharedDoor_AskedToRenewATalosCluster_RenewsEntKubesKubeconfig()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        // Act
        BareMetalOutcome outcome = await door.RenewCertificatesAsync(tenantId, clusterId);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        CertificateWatch.KubeconfigRunsOut((await OurKubeconfig(clusterId)).ConfigYaml).Should().Be(PretendMachines.RenewedUntil);
    }

    [Fact]
    public async Task TheKubeconfigSchedule_LooksOnceADay_WhileTheKubeconfigHasLongToRun()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        DateTime first = PretendMachines.TheDayItWasBuilt;

        // Act & Assert — three passes in one day, then one the day after.
        await KubeconfigSchedule().RunOnceAsync(first);
        await KubeconfigSchedule().RunOnceAsync(first.AddHours(1));
        await KubeconfigSchedule().RunOnceAsync(first.AddHours(23));
        (await Stored(clusterId)).CertificatesCheckedAt.Should().Be(first);

        await KubeconfigSchedule().RunOnceAsync(first.AddHours(25));
        BareMetalCluster stored = await Stored(clusterId);
        stored.CertificatesCheckedAt.Should().Be(first.AddHours(25));
        stored.CertificatesExpireAt.Should().Be(PretendMachines.BornWith);
        machines.Asked.Should().NotContain(a => a.Contains("kubeconfig"));
    }

    [Theory]
    [InlineData(61, false)]
    [InlineData(60, true)]
    [InlineData(3, true)]
    [InlineData(-10, true)]
    public async Task TheKubeconfigSchedule_RenewsWhenSixtyDaysAreLeft(int daysLeft, bool renews)
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;

        // Act
        await KubeconfigSchedule().RunOnceAsync(PretendMachines.BornWith.AddDays(-daysLeft));

        // Assert
        DateTime expected = renews ? PretendMachines.RenewedUntil : PretendMachines.BornWith;
        CertificateWatch.KubeconfigRunsOut((await OurKubeconfig(clusterId)).ConfigYaml).Should().Be(expected);
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(expected);
    }

    [Fact]
    public async Task TheKubeconfigSchedule_WhenARenewalDidNotWork_TriesAgainOnTheNextPass_NotTheNextDay()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;
        DateTime due = PretendMachines.BornWith.AddDays(-50);
        machines.Dies("10.0.0.21");
        await KubeconfigSchedule().RunOnceAsync(due);
        machines.Revives("10.0.0.21");

        // Act — an hour later.
        await KubeconfigSchedule().RunOnceAsync(due.AddHours(1));

        // Assert
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(PretendMachines.RenewedUntil);
    }

    [Fact]
    public async Task TheKubeconfigSchedule_AfterARenewal_DoesNotRenewAgain()
    {
        // Arrange
        await ACluster(controlPlanes: 1);
        machines.HandsOutKubeconfigsUntil = PretendMachines.RenewedUntil;
        DateTime due = PretendMachines.BornWith.AddDays(-50);

        // Act
        await KubeconfigSchedule().RunOnceAsync(due);
        await KubeconfigSchedule().RunOnceAsync(due.AddHours(1));
        await KubeconfigSchedule().RunOnceAsync(due.AddDays(2));

        // Assert
        machines.Asked.Count(a => a.Contains("kubeconfig")).Should().Be(1);
    }

    [Fact]
    public async Task TheKubeconfigSchedule_LeavesAKubeconfigSomebodyPutInByHandAlone()
    {
        // Arrange — an operator replaced EntKube's kubeconfig with one that carries a token.
        // It has no day to go by, and it is not EntKube's to overwrite.
        Guid clusterId = await ACluster(controlPlanes: 1);
        (bool replaced, string? why, _) = await testDb.CreateVaultService().SetClusterKubeconfigAsync(
            tenantId, clusterId,
            new KubeconfigBundle { ConfigYaml = PretendMachines.TokenKubeconfig, ApiServerUrl = "https://10.0.0.10:6443", ContextName = null },
            updatedBy: "an operator");
        replaced.Should().BeTrue(why);

        // Act — long after a year has passed.
        await KubeconfigSchedule().RunOnceAsync(PretendMachines.BornWith.AddDays(40));

        // Assert
        machines.Asked.Should().NotContain(a => a.Contains("kubeconfig"));
        (await OurKubeconfig(clusterId)).ConfigYaml.Should().Be(PretendMachines.TokenKubeconfig);
    }

    [Theory]
    [InlineData(31, false)]
    [InlineData(30, true)]
    [InlineData(-1, true)]
    public void CertificateWatch_TellsAPersonAboutATalosClusterWhenThirtyDaysAreLeft(int daysLeft, bool tells)
    {
        // Arrange — EntKube renews its kubeconfig at sixty. At thirty it has failed every hour for a month.
        DateTime now = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        BareMetalCluster cluster = new BareMetalCluster
        {
            Base = BareMetalBase.Talos, Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.1",
            CertificatesExpireAt = now.AddDays(daysLeft),
        };

        // Act & Assert
        CertificateWatch.NeedsAPerson(cluster, now).Should().Be(tells);
    }

    // ──────── The kubelet's own certificate, which only a restart of the machine renews ────────

    private static readonly DateTime FirstLook = PretendMachines.TheDayItWasBuilt.AddDays(1);

    private TalosKubeletCertificateWatch KubeletWatch() =>
        new TalosKubeletCertificateWatch(testDb.Factory, Build(), NullLogger<TalosKubeletCertificateWatch>.Instance);

    private async Task AWorker(Guid clusterId, string address)
    {
        machines.Waiting(address);
        BareMetalOutcome added = await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.Worker, fingerprint: null);
        added.Succeeded.Should().BeTrue(added.Message);
        machines.Asked.Clear();
    }

    private async Task<BareMetalMachine> StoredMachine(Guid clusterId, string address) =>
        (await Stored(clusterId)).Machines.Single(m => m.Address == address);

    private int TimesAskedForItsKubeletCertificate(string address) =>
        machines.Asked.Count(a => a.Contains("read") && a.Contains(address));

    [Fact]
    public async Task LookAtKubeletCertificates_WritesDownForEveryMachineWhenItsOwnRunsOut()
    {
        // Arrange — a control plane and a worker, started on different days.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.KubeletCertificateUntil["10.0.0.21"] = FirstLook.AddDays(300);
        machines.KubeletCertificateUntil["10.0.0.31"] = FirstLook.AddDays(200);

        // Act
        int looked = await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, FirstLook);

        // Assert
        looked.Should().Be(2);
        BareMetalMachine controlPlane = await StoredMachine(clusterId, "10.0.0.21");
        controlPlane.KubeletCertificateExpiresAt.Should().Be(FirstLook.AddDays(300));
        controlPlane.KubeletCertificateCheckedAt.Should().Be(FirstLook);
        (await StoredMachine(clusterId, "10.0.0.31")).KubeletCertificateExpiresAt.Should().Be(FirstLook.AddDays(200));
    }

    [Fact]
    public async Task LookAtKubeletCertificates_ReadsOneFileFromEachMachineAndChangesNothing()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act
        await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, FirstLook);

        // Assert — the certificate is public; the key beside it is never asked for.
        machines.Asked.Where(a => !a.Contains("gen")).Should().ContainSingle()
            .Which.Should().ContainInOrder("read", "/var/lib/kubelet/pki/kubelet.crt");
    }

    [Fact]
    public async Task LookAtKubeletCertificates_WhenAMachineDoesNotAnswer_KeepsWhatItKnewAndAsksAgainOnTheNextPass()
    {
        // Arrange — both were looked at; a day later the worker is silent.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.KubeletCertificateUntil["10.0.0.31"] = FirstLook.AddDays(200);
        await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, FirstLook);
        machines.Dies("10.0.0.31");
        await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, FirstLook.AddHours(25));

        BareMetalMachine silent = await StoredMachine(clusterId, "10.0.0.31");
        silent.KubeletCertificateExpiresAt.Should().Be(FirstLook.AddDays(200), "what was seen before is still the best EntKube knows");
        silent.KubeletCertificateCheckedAt.Should().Be(FirstLook, "it was not seen today");

        // Act — an hour later it answers again.
        machines.Revives("10.0.0.31");
        machines.Asked.Clear();
        await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, FirstLook.AddHours(26));

        // Assert — the one that was missed is asked, the one that answered an hour ago is not.
        TimesAskedForItsKubeletCertificate("10.0.0.31").Should().Be(1);
        TimesAskedForItsKubeletCertificate("10.0.0.21").Should().Be(0);
        (await StoredMachine(clusterId, "10.0.0.31")).KubeletCertificateCheckedAt.Should().Be(FirstLook.AddHours(26));
    }

    [Fact]
    public async Task LookAtKubeletCertificates_WhenWhatComesBackIsNotACertificate_WritesNothingDown()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.KubeletCertificateUnreadable.Add("10.0.0.21");

        // Act
        int looked = await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, FirstLook);

        // Assert
        looked.Should().Be(0);
        BareMetalMachine machine = await StoredMachine(clusterId, "10.0.0.21");
        machine.KubeletCertificateExpiresAt.Should().BeNull();
        machine.KubeletCertificateCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task LookAtKubeletCertificates_OfAnotherTenantsCluster_AsksNoMachine()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act
        int looked = await Build().LookAtKubeletCertificatesAsync(Guid.NewGuid(), clusterId, FirstLook);

        // Assert
        looked.Should().Be(0);
        machines.Asked.Should().BeEmpty();
        (await StoredMachine(clusterId, "10.0.0.21")).KubeletCertificateCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task TheKubeletWatch_LooksAtAMachineOnceADay_WhileItsCertificateHasLongToRun()
    {
        // Arrange
        await ACluster(controlPlanes: 1);

        // Act — three passes in one day, then one the day after.
        await KubeletWatch().RunOnceAsync(FirstLook);
        await KubeletWatch().RunOnceAsync(FirstLook.AddHours(1));
        await KubeletWatch().RunOnceAsync(FirstLook.AddHours(23));
        int onTheFirstDay = TimesAskedForItsKubeletCertificate("10.0.0.21");
        await KubeletWatch().RunOnceAsync(FirstLook.AddHours(25));

        // Assert
        onTheFirstDay.Should().Be(1);
        TimesAskedForItsKubeletCertificate("10.0.0.21").Should().Be(2);
    }

    [Fact]
    public async Task TheKubeletWatch_LooksEveryPassAtAMachineSomebodyWasToldAbout_SoARestartIsSeenWithinTheHour()
    {
        // Arrange — twenty days left, so the advisor has spoken. Then the machine is restarted.
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.KubeletCertificateUntil["10.0.0.21"] = FirstLook.AddDays(20);
        await KubeletWatch().RunOnceAsync(FirstLook);
        machines.KubeletCertificateUntil["10.0.0.21"] = FirstLook.AddYears(1);

        // Act — an hour later.
        await KubeletWatch().RunOnceAsync(FirstLook.AddHours(1));

        // Assert
        (await StoredMachine(clusterId, "10.0.0.21")).KubeletCertificateExpiresAt.Should().Be(FirstLook.AddYears(1));
    }

    [Fact]
    public async Task TheKubeletWatch_LeavesAKubeadmClustersMachinesAlone()
    {
        // Arrange — the same row, said to run kubeadm: its machines are not Talos' to ask.
        Guid clusterId = await ACluster(controlPlanes: 1);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        // Act
        await KubeletWatch().RunOnceAsync(FirstLook);

        // Assert
        machines.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData(31, false)]
    [InlineData(30, true)]
    [InlineData(-1, true)]
    public void CertificateWatch_NamesTheMachinesWhoseKubeletCertificateHasThirtyDaysLeft(int daysLeft, bool named)
    {
        // Arrange
        DateTime now = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        BareMetalCluster cluster = ATalosClusterWith(
            new BareMetalMachine { Address = "10.0.0.21", State = BareMetalMachineState.Member, KubeletCertificateExpiresAt = now.AddDays(daysLeft) },
            new BareMetalMachine { Address = "10.0.0.22", State = BareMetalMachineState.Member, KubeletCertificateExpiresAt = now.AddDays(200) });

        // Act
        IReadOnlyList<BareMetalMachine> told = CertificateWatch.KubeletsThatNeedARestart(cluster, now);

        // Assert
        told.Select(m => m.Address).Should().Equal(named ? ["10.0.0.21"] : []);
    }

    [Fact]
    public void CertificateWatch_SaysNothingAboutAKubeletNobodyHasLookedAt_OrAMachineThatIsNotInTheCluster()
    {
        // Arrange — there is no day to go by for the first, and the second is on its way out.
        DateTime now = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        BareMetalCluster cluster = ATalosClusterWith(
            new BareMetalMachine { Address = "10.0.0.21", State = BareMetalMachineState.Member },
            new BareMetalMachine { Address = "10.0.0.22", State = BareMetalMachineState.Failed, KubeletCertificateExpiresAt = now.AddDays(3) });

        // Act & Assert
        CertificateWatch.KubeletsThatNeedARestart(cluster, now).Should().BeEmpty();
    }

    [Fact]
    public void CertificateWatch_NamesTheMachineThatRunsOutFirst_First()
    {
        // Arrange
        DateTime now = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        BareMetalCluster cluster = ATalosClusterWith(
            new BareMetalMachine { Address = "10.0.0.21", State = BareMetalMachineState.Member, KubeletCertificateExpiresAt = now.AddDays(25) },
            new BareMetalMachine { Address = "10.0.0.22", State = BareMetalMachineState.Member, KubeletCertificateExpiresAt = now.AddDays(4) });

        // Act & Assert
        CertificateWatch.KubeletsThatNeedARestart(cluster, now).Select(m => m.Address).Should().Equal("10.0.0.22", "10.0.0.21");
    }

    private static BareMetalCluster ATalosClusterWith(params BareMetalMachine[] machines) =>
        new BareMetalCluster
        {
            Base = BareMetalBase.Talos, Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.1",
            Machines = [.. machines],
        };

    [Fact]
    public void CertificateRunsOut_OfAFileWithSeveralCertificates_IsTheDayTheFirstOfThemRunsOut()
    {
        // Arrange — the kubelet writes its certificate and the authority it made up for it into one file.
        DateTime sooner = new DateTime(2027, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        string file = PretendMachines.CertificateUntil(sooner.AddDays(40)) + PretendMachines.CertificateUntil(sooner);

        // Act & Assert
        CertificateWatch.CertificateRunsOut(file).Should().Be(sooner);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rpc error: code = Unavailable desc = connection refused")]
    [InlineData("-----BEGIN CERTIFICATE-----\nnot base64 at all\n-----END CERTIFICATE-----\n")]
    public void CertificateRunsOut_OfSomethingThatIsNotACertificate_IsNotKnown(string? file)
    {
        CertificateWatch.CertificateRunsOut(file).Should().BeNull();
    }

    // ──────── Restarting a machine ────────

    private static readonly DateTime RestartDay = PretendMachines.TheDayItWasBuilt.AddDays(340);

    private async Task<Guid> MachineId(Guid clusterId, string address) => (await StoredMachine(clusterId, address)).Id;

    [Fact]
    public async Task RestartMachine_OfAWorker_TellsItToRestartAndComesBackWhenItIsRunningAgain()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — the one machine was told, and EntKube saw that it had started anew.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("10.0.0.31").And.Contain("running again");
        machines.Asked.Where(a => a.Contains("reboot")).Should().ContainSingle()
            .Which.Should().Contain("10.0.0.31").And.Contain("--wait=false");
        machines.Restarts.Should().Equal("10.0.0.31");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull("the restart is over");
    }

    [Fact]
    public async Task RestartMachine_OfAWorker_AsksNothingAboutEtcd()
    {
        // Arrange — a worker holds no seat, so the control plane's health has no say.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");

        // Act
        await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        machines.Asked.Should().NotContain(a => a.Contains("etcd"));
    }

    [Fact]
    public async Task RestartMachine_ReadsItsKubeletCertificateAgain_SoTheAdvisorGoesQuietAtOnce()
    {
        // Arrange — the advisor asked for this restart: twenty days were left.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.KubeletCertificateUntil["10.0.0.21"] = RestartDay.AddDays(300);
        machines.KubeletCertificateUntil["10.0.0.31"] = RestartDay.AddDays(20);
        await Build().LookAtKubeletCertificatesAsync(tenantId, clusterId, RestartDay);
        CertificateWatch.KubeletsThatNeedARestart(await Stored(clusterId), RestartDay).Should().ContainSingle();
        machines.KubeletCertificateAfterARestart = RestartDay.AddYears(1);

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalMachine restarted = await StoredMachine(clusterId, "10.0.0.31");
        restarted.KubeletCertificateExpiresAt.Should().Be(RestartDay.AddYears(1));
        restarted.KubeletCertificateCheckedAt.Should().Be(RestartDay);
        CertificateWatch.KubeletsThatNeedARestart(await Stored(clusterId), RestartDay).Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_OfAControlPlane_InAHealthyCluster_WaitsUntilItsEtcdAnswersAgain()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        await AControlPlaneMore(clusterId, "10.0.0.23");
        machines.EtcdStaysDownAfterARestartFor = 2;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.22"), RestartDay);

        // Assert — it did not come back with the answer while etcd on that machine was still starting.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Restarts.Should().Equal("10.0.0.22");
        machines.EtcdStaysDownAfterARestartFor.Should().BeLessThanOrEqualTo(0);
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RestartMachine_OfAControlPlane_WhileAnotherIsNotAnswering_IsRefusedBeforeAnyMachineIsTouched()
    {
        // Arrange — three control planes, one dead. Restarting a second would stop etcd.
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        await AControlPlaneMore(clusterId, "10.0.0.23");
        machines.Dies("10.0.0.23");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.22"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("1 of 3");
        machines.Restarts.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RestartMachine_OfTheOnlyControlPlane_IsAllowed()
    {
        // Arrange — there is no other way to restart it, and the operator was told what it costs.
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.21"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Restarts.Should().Equal("10.0.0.21");
    }

    [Fact]
    public async Task RestartMachine_WhileAnotherControlPlaneChangeIsRunning_IsRefused()
    {
        // Arrange — somebody else's change began a minute ago.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.ChangeInProgress = "adding 10.0.0.29";
            stored.ChangeStartedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Act — even a worker: one thing at a time happens to a cluster's machines.
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("one at a time");
        machines.Restarts.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().Be("adding 10.0.0.29", "the other change still holds the mark");
    }

    [Fact]
    public async Task RestartMachine_ThatAnswersAgainButIsStillStarting_IsWaitedFor()
    {
        // Arrange — a machine answers questions well before everything on it runs.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.StaysStartingAfterARestartFor = 2;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — "running again" was said only after the machine said so itself.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.StaysStartingAfterARestartFor.Should().BeLessThanOrEqualTo(0);
    }

    [Fact]
    public async Task RestartMachine_HoldsTheClustersMarkWhileTheMachineIsAway()
    {
        // Arrange — at the moment the machine goes down, we look at what the cluster says is happening to it.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        string? markWhileAway = null;

        machines.OnRestart = _ =>
        {
            using ApplicationDbContext db = testDb.CreateContext();
            markWhileAway = db.BareMetalClusters.Single(b => b.ClusterId == clusterId).ChangeInProgress;
        };

        // Act
        await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — so that nobody adds, removes or restores in the middle of it.
        markWhileAway.Should().Be("restarting 10.0.0.31");
    }

    [Fact]
    public async Task RestartMachine_ThatDoesNotAnswer_IsRefusedAndSaysItCannotBeAsked()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.Dies("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31").And.Contain("does not answer");
        machines.Asked.Should().NotContain(a => a.Contains("reboot"));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RestartMachine_ThatDoesNotComeBack_SaysSoAndGivesTheMarkBack()
    {
        // Arrange — it takes the order and is never seen to have started anew.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.NeverRestarts("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31").And.Contain("has not come back");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull("a restart that hangs must not lock the cluster");
    }

    [Fact]
    public async Task RestartMachine_ThatIsStillJoining_IsRefusedBeforeAnyMachineIsAsked()
    {
        // Arrange — the worker was handed its configuration and has not been seen up yet.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        Guid machineId = await MachineId(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalMachines.SingleAsync(m => m.Id == machineId)).State = BareMetalMachineState.Joining;
            await db.SaveChangesAsync();
        }

        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId, RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31").And.Contain("not a settled member");
        machines.Asked.Should().BeEmpty();
    }

    // ──────── Moving the work away before a restart ────────

    [Fact]
    public async Task RestartMachine_MovesTheWorkAwayBeforeTheOrder_AndLetsItBackWhenTheMachineRuns()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — emptied while the machine was still on its old start, opened again after the new one.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("moved to other machines first");
        nodesEmptied.Should().Equal(("10.0.0.31", 0));
        nodesReopened.Should().Equal(("10.0.0.31", 1));
    }

    [Fact]
    public async Task RestartMachine_ToldNotToMoveTheWork_LeavesTheNodeAlone()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(
            tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay, withoutMovingWork: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().NotContain("moved");
        machines.Restarts.Should().Equal("10.0.0.31");
        nodesEmptied.Should().BeEmpty();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_WhoseWorkCannotBeMoved_IsNotRestarted_AndItsNodeIsOpenedAgain()
    {
        // Arrange — something on the machine may not be interrupted, and Kubernetes says so.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: false, Problem: "Cannot evict pod as it would violate the pod's disruption budget.");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — the operator reads why, and how to restart it anyway.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("disruption budget").And.Contain("was not restarted").And.Contain("without moving");
        machines.Asked.Should().NotContain(a => a.Contains("reboot"));
        nodesReopened.Should().Equal(("10.0.0.31", 0));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RestartMachine_WhoseNodeWasAlreadyClosed_LeavesItClosedAndSaysSo()
    {
        // Arrange — somebody closed the node to new work before, for a reason we do not know.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: true, Problem: null);

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("left closed");
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_WhoseWorkCannotBeMoved_AndWhoseNodeWasAlreadyClosed_LeavesItClosed()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: true, Problem: "timed out");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_OfTheOnlyMachine_MovesNothing_BecauseThereIsNowhereToMoveItTo()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.21"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        nodesEmptied.Should().BeEmpty();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_ThatDoesNotComeBack_StillHasItsNodeOpenedAgain()
    {
        // Arrange — when it does come back, by itself or by hand, it should take work again.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.NeverRestarts("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("has not come back");
        nodesReopened.Should().ContainSingle().Which.Address.Should().Be("10.0.0.31");
    }

    [Fact]
    public async Task RestartMachine_WhoseNodeCannotBeOpenedAgain_StillSucceeds_AndTellsTheOperatorToOpenIt()
    {
        // Arrange — the machine is back; only the last step did not work.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        nodeCannotBeReopened = "the server is currently unable to handle the request";

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("running again").And.Contain("still closed").And.Contain("unable to handle the request").And.Contain("Nodes tab");
        nodesReopened.Count.Should().BeGreaterThan(1, "the cluster's API may need a moment after a control plane restarts, so it is asked more than once");
    }

    [Fact]
    public async Task RestartMachine_ThatDoesNotAnswer_HasNothingMovedOffIt()
    {
        // Arrange — it cannot be restarted from here, so there is no reason to disturb what runs on it.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.Dies("10.0.0.31");

        // Act
        await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_OfAControlPlaneThatMayNotBeRestarted_HasNothingMovedOffIt()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        await AControlPlaneMore(clusterId, "10.0.0.23");
        machines.Dies("10.0.0.23");

        // Act
        await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.22"), RestartDay);

        // Assert
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSharedDoor_AskedToRestartWithoutMovingTheWork_PassesThatOn()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        // Act
        BareMetalOutcome outcome = await door.RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), withoutMovingWork: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartMachine_OfAnotherTenantsCluster_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        Guid machineId = await MachineId(clusterId, "10.0.0.21");
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(Guid.NewGuid(), clusterId, machineId, RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Be("Machine not found in this cluster.");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSharedDoor_AskedToRestartAMachineOfAKubeadmCluster_LeavesItToTheKubeadmService()
    {
        // Arrange — the same row, said to run kubeadm. It has no SSH key in the vault, which
        // is the first thing the kubeadm service looks for: that is how we see who was asked.
        Guid clusterId = await ACluster(controlPlanes: 1);
        Guid machineId = await MachineId(clusterId, "10.0.0.21");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        machines.Asked.Clear();
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        // Act
        Func<Task> act = () => door.RestartMachineAsync(tenantId, clusterId, machineId);

        // Assert — and no Talos machine heard anything.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*SSH key is not in the vault*");
        machines.Asked.Should().BeEmpty();
    }

    // ──────── Restarting every machine, one at a time ────────

    private RollingRestart Rolling() =>
        new RollingRestart(testDb.Factory, Build(), NoKubeadm(), NullLogger<RollingRestart>.Instance);

    /// <summary>Three control planes and two workers, all settled members.</summary>
    private async Task<Guid> AClusterOfFive()
    {
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        await AControlPlaneMore(clusterId, "10.0.0.23");
        await AWorker(clusterId, "10.0.0.32");
        await AWorker(clusterId, "10.0.0.31");
        machines.Asked.Clear();
        return clusterId;
    }

    private async Task<List<string>> StillWaiting(Guid clusterId) =>
        (await Stored(clusterId)).Machines.Where(m => m.RestartQueuedAt is not null).Select(m => m.Address).Order().ToList();

    [Fact]
    public async Task RestartAll_PutsEveryMachineInLine_AndTouchesNoneOfThemYet()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Assert — the restarting itself is done in the background, one machine at a time.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("5 machines").And.Contain("one at a time");
        (await StillWaiting(clusterId)).Should().HaveCount(5);
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().Be(RestartDay);
        stored.RestartAllNote.Should().BeNull();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task RestartAll_LeavesOutAMachineThatIsNotASettledMember()
    {
        // Arrange — one worker is still joining; it is in the middle of something else.
        Guid clusterId = await AClusterOfFive();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalMachines.SingleAsync(m => m.Address == "10.0.0.32")).State = BareMetalMachineState.Joining;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Assert
        outcome.Message.Should().Contain("4 machines");
        (await StillWaiting(clusterId)).Should().NotContain("10.0.0.32");
    }

    [Fact]
    public async Task RestartAll_WhenNoMachineIsASettledMember_IsRefused_AndNothingBegins()
    {
        // Arrange — the only machine never finished joining.
        Guid clusterId = await ACluster(controlPlanes: 1);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalMachines.SingleAsync(m => m.Address == "10.0.0.21")).State = BareMetalMachineState.Failed;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Assert — a run with nobody in line would "finish" at once and say every machine was restarted.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("no settled machines");
        (await Stored(clusterId)).RestartAllStartedAt.Should().BeNull();
    }

    [Fact]
    public async Task RestartAll_WhileOneIsAlreadyRunning_IsRefused()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act
        BareMetalOutcome again = await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: true, RestartDay.AddMinutes(1));

        // Assert — and the first one's choices stand.
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain("already being restarted");
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().Be(RestartDay);
        stored.RestartAllWithoutMovingWork.Should().BeFalse();
    }

    [Fact]
    public async Task RestartAll_OfAnotherTenantsCluster_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Rolling().AskAsync(Guid.NewGuid(), clusterId, withoutMovingWork: false, RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Be("Bare-metal cluster not found.");
        (await StillWaiting(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSharedDoor_HandsARestartOfAllMachinesToTheLine()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        // Act
        BareMetalOutcome asked = await door.RestartAllMachinesAsync(tenantId, clusterId, withoutMovingWork: true);
        BareMetalCluster running = await Stored(clusterId);
        BareMetalOutcome stopped = await door.StopRestartingAllMachinesAsync(tenantId, clusterId);

        // Assert
        asked.Succeeded.Should().BeTrue(asked.Message);
        running.RestartAllStartedAt.Should().NotBeNull();
        running.RestartAllWithoutMovingWork.Should().BeTrue("the operator's choice is passed on");
        stopped.Succeeded.Should().BeTrue(stopped.Message);
        (await StillWaiting(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARunThatCannotEvenReachItsMachines_EndsWithTheReason_InsteadOfTryingForEver()
    {
        // Arrange — a kubeadm cluster whose SSH key is not in the vault. Asking for a restart
        // of one of its machines does not answer "no": it fails outright.
        Guid clusterId = await AClusterOfFive();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert — left alone, every pass would fail the same way, and the panel would say
        // "restarting" until somebody thought to stop it.
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull();
        stored.RestartAllNote.Should().StartWith("Stopped at 10.0.0.31").And.Contain("SSH key is not in the vault");
        stored.RestartAllNote.Should().Contain("Not restarted: 10.0.0.31, 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
        (await StillWaiting(clusterId)).Should().BeEmpty();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TheOrder_IsWorkersFirst_ThenControlPlanes_EachByAddress()
    {
        // Arrange — a restart that goes wrong costs least on a worker, so those go first.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act
        List<string> order = RollingRestart.InOrder(await Stored(clusterId)).Select(m => m.Address).ToList();

        // Assert
        order.Should().Equal("10.0.0.31", "10.0.0.32", "10.0.0.21", "10.0.0.22", "10.0.0.23");
    }

    [Fact]
    public void TheOrder_DoesNotDependOnHowTheMachinesHappenToBeListed()
    {
        // Arrange — the same five machines, handed over in the opposite order. A database
        // returns rows in whatever order suits it, so the line must not lean on that.
        BareMetalMachine Waiting(string address, BareMetalMachineRole role) =>
            new BareMetalMachine { Address = address, Role = role, State = BareMetalMachineState.Member, RestartQueuedAt = RestartDay };

        BareMetalCluster cluster = new BareMetalCluster
        {
            Endpoint = "https://10.0.0.10:6443",
            KubernetesVersion = "1.37.1",
            Machines =
            [
                Waiting("10.0.0.23", BareMetalMachineRole.ControlPlane),
                Waiting("10.0.0.32", BareMetalMachineRole.Worker),
                Waiting("10.0.0.22", BareMetalMachineRole.ControlPlane),
                Waiting("10.0.0.31", BareMetalMachineRole.Worker),
                Waiting("10.0.0.21", BareMetalMachineRole.ControlPlane),
            ],
        };

        // Act
        List<string> order = RollingRestart.InOrder(cluster).Select(m => m.Address).ToList();

        // Assert
        order.Should().Equal("10.0.0.31", "10.0.0.32", "10.0.0.21", "10.0.0.22", "10.0.0.23");
    }

    [Fact]
    public async Task APass_RestartsOneMachine_TheFirstInLine_AndLeavesTheRestWaiting()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert
        machines.Restarts.Should().Equal("10.0.0.31");
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23", "10.0.0.32");
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull("four machines are still to come");
    }

    [Fact]
    public async Task PassAfterPass_EveryMachineIsRestartedOnce_InOrder_AndThenItSaysSo()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act — more passes than machines: the extra ones must find nothing to do.
        for (int pass = 0; pass < 8; pass++)
        {
            await Rolling().RunOnceAsync(RestartDay.AddMinutes(pass));
        }

        // Assert
        machines.Restarts.Should().Equal("10.0.0.31", "10.0.0.32", "10.0.0.21", "10.0.0.22", "10.0.0.23");
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull("the run is over");
        stored.RestartAllNote.Should().Contain("Every machine was restarted");
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task APass_PassesOnTheChoiceNotToMoveTheWork()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: true, RestartDay);

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert
        machines.Restarts.Should().Equal("10.0.0.31");
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task APass_MovesTheWorkFirst_WhenThatWasChosen()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert
        nodesEmptied.Should().Equal(("10.0.0.31", 0));
    }

    [Fact]
    public async Task AMachineThatCannotBeRestarted_StopsTheWholeRun_AndTheNoteSaysWhereAndWhy()
    {
        // Arrange — the first worker is restarted; the second does not answer.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);
        machines.Dies("10.0.0.32");

        // Act
        for (int pass = 0; pass < 6; pass++)
        {
            await Rolling().RunOnceAsync(RestartDay.AddMinutes(pass));
        }

        // Assert — going on to the control planes with a machine in an unknown state is how a
        // bad day gets worse, so nothing after it is touched.
        machines.Restarts.Should().Equal("10.0.0.31");
        (await StillWaiting(clusterId)).Should().BeEmpty();
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull();
        stored.RestartAllNote.Should().StartWith("Stopped at 10.0.0.32").And.Contain("does not answer");
        stored.RestartAllNote.Should().Contain("Not restarted: 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    [Fact]
    public async Task WhileSomethingElseIsChangingTheCluster_APassWaits_AndTheRunGoesOnAfterwards()
    {
        // Arrange — somebody is adding a machine. That is no failure of the restart.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster busy = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            busy.ChangeInProgress = "adding 10.0.0.29";
            busy.ChangeStartedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert
        machines.Restarts.Should().BeEmpty();
        (await StillWaiting(clusterId)).Should().HaveCount(5);
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull();

        // And when the other change is over, the next pass takes the first machine.
        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).EndChange();
            await db.SaveChangesAsync();
        }

        await Rolling().RunOnceAsync(RestartDay.AddMinutes(1));
        machines.Restarts.Should().Equal("10.0.0.31");
    }

    [Fact]
    public async Task StoppingTheRun_LeavesTheMachinesThatWereWaitingAlone_AndSaysWhoStoppedIt()
    {
        // Arrange — one machine done, four to go.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);
        await Rolling().RunOnceAsync(RestartDay);

        // Act
        BareMetalOutcome stopped = await Rolling().StopAsync(tenantId, clusterId);
        await Rolling().RunOnceAsync(RestartDay.AddMinutes(1));

        // Assert
        stopped.Succeeded.Should().BeTrue(stopped.Message);
        machines.Restarts.Should().Equal("10.0.0.31");
        (await StillWaiting(clusterId)).Should().BeEmpty();
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull();
        stored.RestartAllNote.Should().StartWith("Stopped by an operator").And.Contain("Not restarted: 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    [Fact]
    public async Task StoppingWhenNothingIsRunning_SaysSo()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome stopped = await Rolling().StopAsync(tenantId, clusterId);

        // Assert
        stopped.Succeeded.Should().BeFalse();
        stopped.Message.Should().Contain("not being restarted");
    }

    [Fact]
    public async Task AMachineWhoseTurnHasAlreadyBeenTaken_IsNotRestartedASecondTime()
    {
        // Arrange — two copies of EntKube run side by side. Both saw 10.0.0.31 first in line;
        // the other copy has restarted it and taken it out of the line since.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);
        Guid machineId = await MachineId(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalMachines.SingleAsync(m => m.Id == machineId)).RestartQueuedAt = null;
            await db.SaveChangesAsync();
        }

        // Act — this copy still goes by what it saw.
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId, RestartDay, onlyInItsTurn: true);

        // Assert
        outcome.NothingWasTried.Should().BeTrue();
        machines.Asked.Should().NotContain(a => a.Contains("reboot"));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task AMachineIsOutOfTheLine_BeforeTheClusterIsLetGoOf()
    {
        // Arrange — if the cluster were let go of first, another copy of EntKube could take the
        // same machine in the moment between. So we look while the cluster is still held.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);
        DateTime? queuedWhileHeld = DateTime.MaxValue;
        string? markWhileLooking = null;

        onNodeReopened = address =>
        {
            using ApplicationDbContext db = testDb.CreateContext();
            queuedWhileHeld = db.BareMetalMachines.Single(m => m.Address == address).RestartQueuedAt;
            markWhileLooking = db.BareMetalClusters.Single(b => b.ClusterId == clusterId).ChangeInProgress;
        };

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert
        markWhileLooking.Should().Be("restarting 10.0.0.31");
        queuedWhileHeld.Should().BeNull();
    }

    [Fact]
    public async Task RestartingAMachineByHand_TakesItOutOfTheLine_SoItIsNotRestartedTwice()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay);

        // Act — the operator restarts the last control plane themselves, out of turn.
        BareMetalOutcome byHand = await Build().RestartMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.23"), RestartDay);

        // Assert
        byHand.Succeeded.Should().BeTrue(byHand.Message);
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.31", "10.0.0.32");
    }

    [Fact]
    public async Task APass_LeavesAClusterAlone_ThatNobodyAskedToRestart()
    {
        // Arrange
        await AClusterOfFive();

        // Act
        await Rolling().RunOnceAsync(RestartDay);

        // Assert
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task AMachineRemovedWhileItWaited_DoesNotHoldTheRunUp()
    {
        // Arrange — only one worker is in line, and it is taken out of the cluster.
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: true, RestartDay);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.BareMetalMachines.Remove(await db.BareMetalMachines.SingleAsync(m => m.Address == "10.0.0.31"));
            await db.SaveChangesAsync();
        }

        // Act
        for (int pass = 0; pass < 3; pass++)
        {
            await Rolling().RunOnceAsync(RestartDay.AddMinutes(pass));
        }

        // Assert
        machines.Restarts.Should().Equal("10.0.0.21");
        (await Stored(clusterId)).RestartAllNote.Should().Contain("Every machine was restarted");
    }

    // ──────── Upgrading Talos on a machine ────────

    private const string Target = BareMetalPlan.TalosVersion;
    private const string Older = "v1.14.6";
    private static readonly string StockImage = $"factory.talos.dev/metal-installer/{BareMetalPlan.StockTalosSchematic}:{Target}";

    /// <summary>One control plane and one worker, 10.0.0.31, both on an older Talos than EntKube works with.</summary>
    private async Task<Guid> AnOlderClusterWithAWorker()
    {
        Guid clusterId = await ACluster(controlPlanes: 1);
        await AWorker(clusterId, "10.0.0.31");
        machines.RunsUnlessTold = Older;
        return clusterId;
    }

    private async Task SetInstallImage(Guid clusterId, string? image)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).InstallImage = image;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task UpgradeMachine_OfAWorker_MovesItsWorkFirst_UpgradesIt_AndSaysFromWhatToWhat()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — in that order: the work is moved while the machine is still up, and the
        // node takes work again only when the machine has been seen back on the new release.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain($"10.0.0.31 was upgraded from Talos {Older} to {Target} and is running again").And.Contain("moved to other machines first");
        machines.Upgrades.Should().Equal(("10.0.0.31", StockImage));
        machines.Asked.Single(a => a.Contains("upgrade")).Should().Contain("--drain=false", "EntKube moves the work, not Talos");
        machines.VersionOf("10.0.0.31").Should().Be(Target);
        nodesEmptied.Should().Equal(("10.0.0.31", 0));
        nodesReopened.Should().Equal(("10.0.0.31", 1));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull("the upgrade is over");
    }

    [Fact]
    public async Task UpgradeMachine_ReadsItsKubeletCertificateAgain_BecauseAnUpgradeIsARestart()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.KubeletCertificateAfterARestart = RestartDay.AddYears(1);

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalMachine upgraded = await StoredMachine(clusterId, "10.0.0.31");
        upgraded.KubeletCertificateExpiresAt.Should().Be(RestartDay.AddYears(1));
        upgraded.KubeletCertificateCheckedAt.Should().Be(RestartDay);
    }

    [Fact]
    public async Task UpgradeMachine_OfAClusterInstalledFromItsOwnImage_KeepsTheImage_AndRemembersTheNewReleaseForMachinesAddedLater()
    {
        // Arrange — the image carries iSCSI for replicated volumes. Stock Talos would lose it.
        Guid clusterId = await AnOlderClusterWithAWorker();
        await SetInstallImage(clusterId, $"factory.talos.dev/metal-installer/abc123:{Older}");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Upgrades.Should().Equal(("10.0.0.31", $"factory.talos.dev/metal-installer/abc123:{Target}"));
        (await Stored(clusterId)).InstallImage.Should().Be($"factory.talos.dev/metal-installer/abc123:{Target}", "a machine added tomorrow must not be installed with the old release");
    }

    [Fact]
    public async Task UpgradeMachine_OfAClusterOnStockTalos_LeavesTheClusterWithoutAnImageOfItsOwn()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();

        // Act
        await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — "no image of its own" already means the release EntKube works with.
        (await Stored(clusterId)).InstallImage.Should().BeNull();
    }

    [Fact]
    public async Task UpgradeMachine_ThatAlreadyRunsTheRelease_IsRefused_AndNothingIsTouched()
    {
        // Arrange — asked anyway, Talos would install the same release again and restart the machine.
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.Runs("10.0.0.31", Target);

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31").And.Contain($"already runs Talos {Target}");
        machines.Upgrades.Should().BeEmpty();
        machines.Restarts.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty("nothing is moved off a machine that will not be upgraded");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Theory]
    [InlineData("v1.14.8", "newer than")]
    [InlineData("v1.12.12", "one minor release at a time")]
    [InlineData("something-else", "cannot tell")]
    public async Task UpgradeMachine_ThatTheRulesDoNotAllow_IsRefused_AndNothingIsTouched(string runs, string why)
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.Runs("10.0.0.31", runs);

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31").And.Contain(why);
        machines.Upgrades.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task UpgradeMachine_ThatDoesNotSayWhichReleaseItRuns_IsRefused()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.VersionUnreadable.Add("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 did not say which Talos release it runs");
        machines.Upgrades.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradeMachine_WhenTheClustersImageNamesNoRelease_IsRefused_AndNothingIsTouched()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        await SetInstallImage(clusterId, "registry.internal/talos/installer:production");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("registry.internal/talos/installer:production").And.Contain("does not end in a Talos release");
        machines.Upgrades.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradeMachine_WhenTheImageCannotBeFetched_SaysWhy_AndOpensTheNodeAgain()
    {
        // Arrange — the site's registry does not hold the new release yet.
        Guid clusterId = await AnOlderClusterWithAWorker();
        await SetInstallImage(clusterId, $"registry.internal/talos/installer:{Older}");
        machines.NoSuchImage.Add($"registry.internal/talos/installer:{Target}");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — the machine is as it was, and so is what the cluster remembers.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 was not upgraded").And.Contain("error pulling image");
        machines.Restarts.Should().BeEmpty();
        machines.VersionOf("10.0.0.31").Should().Be(Older);
        nodesReopened.Should().Equal(("10.0.0.31", 0));
        BareMetalCluster stored = await Stored(clusterId);
        stored.InstallImage.Should().Be($"registry.internal/talos/installer:{Older}");
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task UpgradeMachine_ThatComesBackOnTheReleaseItHad_SaysSo_AndCountsAsNotDone()
    {
        // Arrange — Talos keeps the old release beside the new one and goes back to it
        // when the new one does not start.
        Guid clusterId = await AnOlderClusterWithAWorker();
        await SetInstallImage(clusterId, $"factory.talos.dev/metal-installer/abc123:{Older}");
        machines.GoesBackToTheOldRelease.Add("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain($"10.0.0.31 is running again, but on Talos {Older}").And.Contain("goes back");
        nodesReopened.Should().Equal(("10.0.0.31", 1));
        (await Stored(clusterId)).InstallImage.Should().Be($"factory.talos.dev/metal-installer/abc123:{Older}", "nothing was upgraded");
    }

    [Fact]
    public async Task UpgradeMachine_ThatIsNotSeenBack_SaysWhatTalosSaid_AndLetsGoOfTheCluster()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.NeverRestarts("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert — the last thing talosctl said, not its whole account of the upgrade.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 was not upgraded").And.Contain("timeout waiting for the node to come back").And.NotContain("retrying");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull("a machine that stays away must not lock the cluster");
    }

    [Fact]
    public async Task UpgradeMachine_WithoutMovingTheWork_AsksNothingOfKubernetes()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(
            tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay, withoutMovingWork: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().NotContain("moved to other machines");
        machines.Upgrades.Should().ContainSingle();
        nodesEmptied.Should().BeEmpty();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradeMachine_WhenTheWorkMayNotBeMoved_IsRefused_AndTheMachineKeepsItsRelease()
    {
        // Arrange — a workload said its one pod may not be interrupted.
        Guid clusterId = await AnOlderClusterWithAWorker();
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: false, Problem: "Cannot evict pod as it would violate the pod's disruption budget.");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("could not be moved to other machines, so it was not upgraded").And.Contain("disruption budget");
        outcome.Message.Should().Contain("choose to upgrade it without moving anything first", "the way on is an upgrade, which is what was asked for")
            .And.NotContain("choose to restart it");
        machines.Upgrades.Should().BeEmpty();
        nodesReopened.Should().Equal(("10.0.0.31", 0));
    }

    [Fact]
    public async Task UpgradeMachine_GivesTalosctlLongerThanTalosctlGivesItself()
    {
        // talosctl is told to give up after twenty minutes, and when it does it says why.
        // If EntKube stopped waiting first, the operator would get "timed out" and no reason.

        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        (IReadOnlyList<string> Arguments, TimeSpan Timeout) order = machines.AskedWithPatience.Single(a => a.Arguments.Contains("upgrade"));
        order.Arguments.Should().Contain("20m0s");
        order.Timeout.Should().BeGreaterThan(TimeSpan.FromMinutes(20));
    }

    [Fact]
    public async Task UpgradeMachine_OfAControlPlane_WhileAnotherIsDown_IsRefused_AndNothingIsTouched()
    {
        // Arrange — with one of three away, the two that are left need each other to agree.
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        await AControlPlaneMore(clusterId, "10.0.0.23");
        machines.RunsUnlessTold = Older;
        machines.Dies("10.0.0.23");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.22"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("would leave 1 of 3 control planes answering");
        machines.Upgrades.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradeMachine_OfAControlPlane_WaitsUntilItsEtcdAnswersAgain()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AControlPlaneMore(clusterId, "10.0.0.22");
        await AControlPlaneMore(clusterId, "10.0.0.23");
        machines.RunsUnlessTold = Older;
        machines.EtcdStaysDownAfterARestartFor = 2;

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.22"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.EtcdStaysDownAfterARestartFor.Should().BeLessThan(0, "EntKube kept asking until the seat answered");
    }

    [Fact]
    public async Task UpgradeMachine_WhileSomethingElseIsChangingTheCluster_IsNotTried()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster busy = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            busy.ChangeInProgress = "adding 10.0.0.29";
            busy.ChangeStartedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.NothingWasTried.Should().BeTrue();
        machines.Upgrades.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().Be("adding 10.0.0.29", "the mark is the other change's, not ours to give back");
    }

    [Fact]
    public async Task UpgradeMachine_MarksTheClusterAsBeingUpgraded_WhileItRuns()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        string? markMeanwhile = null;

        machines.OnRestart = _ =>
        {
            using ApplicationDbContext db = testDb.CreateContext();
            markMeanwhile = db.BareMetalClusters.Single(b => b.ClusterId == clusterId).ChangeInProgress;
        };

        // Act
        await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        markMeanwhile.Should().Be("upgrading 10.0.0.31");
    }

    [Fact]
    public async Task UpgradeMachine_ThatDoesNotAnswer_IsRefused_BecauseItCannotBeAsked()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.Dies("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 does not answer, so it cannot be asked to upgrade");
        machines.Upgrades.Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradeMachine_OfAnotherTenantsCluster_FindsNothing()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        Guid machineId = await MachineId(clusterId, "10.0.0.31");
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeMachineAsync(Guid.NewGuid(), clusterId, machineId, RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Be("Machine not found in this cluster.");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TalosVersions_AreAskedOfEveryMachine_AndAMachineThatDoesNotAnswerHasNone()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.Runs("10.0.0.21", Target);
        await AWorker(clusterId, "10.0.0.32");
        machines.Dies("10.0.0.32");

        // Act
        IReadOnlyDictionary<string, string?> versions = await Build().TalosVersionsAsync(tenantId, clusterId);

        // Assert
        versions.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["10.0.0.21"] = Target,
            ["10.0.0.31"] = Older,
            ["10.0.0.32"] = null,
        });
    }

    [Fact]
    public async Task TalosVersions_OfAnotherTenantsCluster_AreNotAskedFor()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        machines.Asked.Clear();

        // Act
        IReadOnlyDictionary<string, string?> versions = await Build().TalosVersionsAsync(Guid.NewGuid(), clusterId);

        // Assert
        versions.Should().BeEmpty();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TalosVersions_OfAKubeadmCluster_AreNotAskedFor()
    {
        // Arrange: the machines of a kubeadm cluster run Linux, and talosctl has nothing to
        // say to them. Asking would only fill the panel with machines that "do not answer".
        Guid clusterId = await AnOlderClusterWithAWorker();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        machines.Asked.Clear();

        // Act
        IReadOnlyDictionary<string, string?> versions = await Build().TalosVersionsAsync(tenantId, clusterId);

        // Assert
        versions.Should().BeEmpty();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSharedDoor_AskedToUpgradeAMachineOfAKubeadmCluster_SaysItIsNotBuilt()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        Guid machineId = await MachineId(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        // Act
        BareMetalOutcome one = await door.UpgradeMachineAsync(tenantId, clusterId, machineId);
        BareMetalOutcome all = await door.UpgradeAllMachinesAsync(tenantId, clusterId, withoutMovingWork: false);

        // Assert
        one.Succeeded.Should().BeFalse();
        one.Message.Should().Contain("only for Talos");
        all.Succeeded.Should().BeFalse();
        all.Message.Should().Contain("only for Talos");
        machines.Upgrades.Should().BeEmpty();
        (await Stored(clusterId)).RestartAllStartedAt.Should().BeNull();
    }

    [Fact]
    public async Task TheSharedDoor_HandsAnUpgradeOfATalosMachineToTheTalosService()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterWithAWorker();
        BareMetalClusters door = new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

        // Act
        BareMetalOutcome outcome = await door.UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.31"), withoutMovingWork: true);
        IReadOnlyDictionary<string, string?> versions = await door.TalosVersionsAsync(tenantId, clusterId);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        nodesEmptied.Should().BeEmpty("the operator's choice not to move the work is passed on");
        versions["10.0.0.31"].Should().Be(Target);
        versions["10.0.0.21"].Should().Be(Older);
    }

    // ──────── Upgrading every machine, one at a time ────────

    private async Task<Guid> AnOlderClusterOfFive()
    {
        Guid clusterId = await AClusterOfFive();
        machines.RunsUnlessTold = Older;
        return clusterId;
    }

    [Fact]
    public async Task UpgradeAll_PutsEveryMachineInLine_AndTouchesNoneOfThemYet()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("5 machines").And.Contain($"upgraded to Talos {Target}").And.Contain("one at a time");
        (await StillWaiting(clusterId)).Should().HaveCount(5);
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().Be(RestartDay);
        stored.RestartAllUpgrades.Should().BeTrue();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task PassAfterPass_EveryMachineIsUpgradedOnce_WorkersFirst_AndThenItSaysSo()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);

        // Act — more passes than machines: the extra ones must find nothing to do.
        for (int pass = 0; pass < 8; pass++)
        {
            await Rolling().RunOnceAsync(RestartDay.AddMinutes(pass));
        }

        // Assert
        machines.Upgrades.Select(u => u.Address).Should().Equal("10.0.0.31", "10.0.0.32", "10.0.0.21", "10.0.0.22", "10.0.0.23");
        machines.Asked.Should().NotContain(a => a.Contains("reboot"), "an upgrade restarts the machine by itself");
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull("the run is over");
        stored.RestartAllNote.Should().StartWith($"Every machine runs Talos {Target} now");
        stored.ChangeInProgress.Should().BeNull();
        (await StillWaiting(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task AMachineThatAlreadyRunsTheRelease_HasHadItsTurn_AndTheRunGoesOnWithoutRestartingIt()
    {
        // Arrange — the first worker was upgraded by hand last week.
        Guid clusterId = await AnOlderClusterOfFive();
        machines.Runs("10.0.0.31", Target);
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);

        // Act
        await Rolling().RunOnceAsync(RestartDay);
        await Rolling().RunOnceAsync(RestartDay.AddMinutes(1));

        // Assert
        machines.Restarts.Should().Equal("10.0.0.32");
        nodesEmptied.Should().Equal(("10.0.0.32", 0));
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23");
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull("three machines are still to come");
    }

    [Fact]
    public async Task AMachineThatCannotBeUpgraded_StopsTheWholeRun_AndTheNoteSaysWhereAndWhy()
    {
        // Arrange — the second worker runs a release two minor releases back.
        Guid clusterId = await AnOlderClusterOfFive();
        machines.Runs("10.0.0.32", "v1.12.12");
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);

        // Act
        for (int pass = 0; pass < 6; pass++)
        {
            await Rolling().RunOnceAsync(RestartDay.AddMinutes(pass));
        }

        // Assert — no control plane is upgraded while a worker shows something is wrong.
        machines.Upgrades.Select(u => u.Address).Should().Equal("10.0.0.31");
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull();
        stored.RestartAllNote.Should().StartWith("Stopped at 10.0.0.32").And.Contain("one minor release at a time");
        stored.RestartAllNote.Should().Contain("Not upgraded: 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    [Fact]
    public async Task StoppingAnUpgradeOfAll_SaysWhichMachinesWereNotUpgraded()
    {
        // Arrange — one machine done, four to go.
        Guid clusterId = await AnOlderClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);
        await Rolling().RunOnceAsync(RestartDay);

        // Act
        BareMetalOutcome stopped = await Rolling().StopAsync(tenantId, clusterId);

        // Assert
        stopped.Succeeded.Should().BeTrue(stopped.Message);
        stopped.Message.Should().Contain("The upgrade of all machines was stopped");
        (await Stored(clusterId)).RestartAllNote.Should().StartWith("Stopped by an operator").And.Contain("Not upgraded: 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    [Fact]
    public async Task ARestartOfAll_AfterAnUpgradeOfAll_RestartsAndUpgradesNothing()
    {
        // Arrange — what the last run was for must not carry over to the next one.
        Guid clusterId = await AnOlderClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);
        await Rolling().StopAsync(tenantId, clusterId);

        // Act
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay.AddHours(1));
        await Rolling().RunOnceAsync(RestartDay.AddHours(1));

        // Assert
        (await Stored(clusterId)).RestartAllUpgrades.Should().BeFalse();
        machines.Upgrades.Should().BeEmpty();
        machines.Asked.Should().Contain(a => a.Contains("reboot"));
    }

    [Fact]
    public async Task UpgradeAll_OfAKubeadmCluster_IsRefused_AndNothingBegins()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterOfFive();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("only for Talos");
        (await StillWaiting(clusterId)).Should().BeEmpty();
        (await Stored(clusterId)).RestartAllStartedAt.Should().BeNull();
    }

    [Fact]
    public async Task UpgradingAMachineByHand_TakesItOutOfTheLine()
    {
        // Arrange
        Guid clusterId = await AnOlderClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, RestartDay, upgrade: true);

        // Act
        BareMetalOutcome byHand = await Build().UpgradeMachineAsync(tenantId, clusterId, await MachineId(clusterId, "10.0.0.23"), RestartDay);

        // Assert
        byHand.Succeeded.Should().BeTrue(byHand.Message);
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.31", "10.0.0.32");
    }

    // ──────── Taking a whole cluster down ────────

    [Fact]
    public async Task Decommission_StoresALastSnapshot_ThenWipesEveryMachine_WorkersFirst()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.22");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null);
        machines.Waiting("10.0.0.31");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);
        machines.Asked.Clear();
        store.Objects.Clear();

        // Act
        BareMetalOutcome outcome = await Build().DecommissionAsync(tenantId, clusterId);

        // Assert — the copy first, so that the decision can still be undone by a restore.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        store.Objects.Should().ContainSingle();
        List<string> wiped = machines.Asked.Where(a => a.Contains("reset")).Select(a => a[a.ToList().IndexOf("--nodes") + 1]).ToList();
        wiped.Should().Equal("10.0.0.31", "10.0.0.21", "10.0.0.22");
        machines.Asked.FindIndex(a => a.Contains("snapshot")).Should().BeLessThan(machines.Asked.FindIndex(a => a.Contains("reset")));
        machines.Asked.Where(a => a.Contains("reset")).Should().OnlyContain(a => a.Contains("--graceful=false"));
        (await Stored(clusterId)).Machines.Should().BeEmpty();
        outcome.Message.Should().Contain("Unregister");
    }

    [Fact]
    public async Task Decommission_OfAClusterWithNowhereToKeepSnapshots_IsRefusedUnlessToldToGoOn()
    {
        // Arrange
        Guid clusterId = await ACluster(withSnapshotDestination: false);

        // Act
        BareMetalOutcome refused = await Build().DecommissionAsync(tenantId, clusterId);
        bool anythingWiped = machines.Asked.Any(a => a.Contains("reset"));
        BareMetalOutcome goneOn = await Build().DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);

        // Assert
        refused.Succeeded.Should().BeFalse();
        refused.Message.Should().Contain("nowhere to keep snapshots");
        anythingWiped.Should().BeFalse();
        goneOn.Succeeded.Should().BeTrue(goneOn.Message);
        (await Stored(clusterId)).Machines.Should().BeEmpty();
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

        /// <summary>The day the pretend cluster is made.</summary>
        public static readonly DateTime TheDayItWasBuilt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        /// <summary>The day the kubeconfig fetched at creation runs out: a year on, as Talos issues them.</summary>
        public static readonly DateTime BornWith = TheDayItWasBuilt.AddYears(1);

        /// <summary>The day a kubeconfig fetched at renewal runs out.</summary>
        public static readonly DateTime RenewedUntil = BornWith.AddDays(305);

        /// <summary>A kubeconfig somebody put in by hand: it carries a token and no certificate.</summary>
        public const string TokenKubeconfig = """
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

        /// <summary>A certificate that lasts a year and runs out on the given day, as a file holds it.</summary>
        public static string CertificateUntil(DateTime runsOut)
        {
            using ECDsa key = ECDsa.Create();
            CertificateRequest request = new CertificateRequest("CN=admin", key, HashAlgorithmName.SHA256);
            using X509Certificate2 certificate = request.CreateSelfSigned(runsOut.AddYears(-1), runsOut);
            return certificate.ExportCertificatePem() + "\n";
        }

        /// <summary>
        /// The day each machine's kubelet certificate runs out. A machine that is not listed
        /// has one from the day the cluster was built.
        /// </summary>
        public Dictionary<string, DateTime> KubeletCertificateUntil { get; } = [];

        private readonly Dictionary<string, int> boots = [];
        private readonly Dictionary<string, string> versions = [];

        /// <summary>The Talos release a machine runs when nothing else was said about it.</summary>
        public string RunsUnlessTold { get; set; } = BareMetalPlan.TalosVersion;

        /// <summary>Say which Talos release a machine runs.</summary>
        public void Runs(string address, string version) => versions[address] = version;

        public string VersionOf(string address) => versions.GetValueOrDefault(address, RunsUnlessTold);

        /// <summary>The machines that were told to upgrade, and the image each was given, in the order it happened.</summary>
        public List<(string Address, string Image)> Upgrades { get; } = [];

        /// <summary>Every time Kubernetes was to be upgraded: the machine asked, the release, and whether it was only to look.</summary>
        public List<(string Address, string To, bool OnlyLook)> KubernetesUpgrades { get; } = [];

        /// <summary>What talosctl says when it cannot upgrade Kubernetes, or null when it can.</summary>
        public string? KubernetesUpgradeFails { get; set; }

        /// <summary>What talosctl says when it only looks and finds the step is not one it can take.</summary>
        public string? KubernetesLookFails { get; set; }

        /// <summary>Images no registry has. A machine told to upgrade from one says so and stays as it is.</summary>
        public HashSet<string> NoSuchImage { get; } = [];

        /// <summary>Machines on which the new release does not start, so that Talos goes back to the one before.</summary>
        public HashSet<string> GoesBackToTheOldRelease { get; } = [];

        /// <summary>Machines that answer the question about their release with something else.</summary>
        public HashSet<string> VersionUnreadable { get; } = [];
        private readonly HashSet<string> neverRestarts = [];
        private string? lastRestarted;

        /// <summary>The machines that started anew because they were told to, in the order it happened.</summary>
        public List<string> Restarts { get; } = [];

        /// <summary>Called at the moment a machine goes down for its restart, so that a test can look around.</summary>
        public Action<string>? OnRestart { get; set; }

        /// <summary>A machine that takes the order to restart and is never seen to have done it.</summary>
        public void NeverRestarts(string address) => neverRestarts.Add(address);

        /// <summary>When set, the day a machine's kubelet certificate runs out once the machine has started anew.</summary>
        public DateTime? KubeletCertificateAfterARestart { get; set; }

        /// <summary>How many more times a machine that was just restarted says it is still starting when asked how it is.</summary>
        public int StaysStartingAfterARestartFor { get; set; }

        /// <summary>How many more times a machine that was just restarted is asked about its etcd before it answers again.</summary>
        public int EtcdStaysDownAfterARestartFor { get; set; }

        /// <summary>Machines that answer the question about their kubelet certificate with something else.</summary>
        public HashSet<string> KubeletCertificateUnreadable { get; } = [];

        /// <summary>The day the certificate runs out in every kubeconfig the machines hand out from now on.</summary>
        public DateTime HandsOutKubeconfigsUntil { get; set; } = BornWith;

        /// <summary>
        /// The administrator's kubeconfig as Talos hands it out: every one carries a certificate
        /// made for the occasion, and that certificate lasts a year.
        /// </summary>
        public static string KubeconfigUntil(DateTime runsOut)
        {
            string inside = Convert.ToBase64String(Encoding.ASCII.GetBytes(CertificateUntil(runsOut)));

            return $"""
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
                    client-certificate-data: {inside}
                """;
        }

        private readonly Dictionary<string, string> stage = [];
        private readonly HashSet<string> silentAfterApply = [];
        private readonly HashSet<string> dead = [];
        private readonly List<string> etcd = [];

        public List<IReadOnlyList<string>> Asked { get; } = [];

        /// <summary>The same commands, each with how long EntKube was willing to wait for it.</summary>
        public List<(IReadOnlyList<string> Arguments, TimeSpan Timeout)> AskedWithPatience { get; } = [];

        /// <summary>How many more times etcd still lists a machine after it was asked to leave.</summary>
        public int SeatLingersAfterLeave { get; set; }

        private string? lingering;

        public Dictionary<string, string> Applied { get; } = [];

        /// <summary>The content of the file etcd was last started from, when it was started from one.</summary>
        public string? RecoveredFrom { get; private set; }

        public void Waiting(string address, string? card = "enp0s2")
        {
            stage[address] = "maintenance";

            if (card is null)
            {
                CardOf.Remove(address);
            }
            else
            {
                CardOf[address] = card;
            }
        }

        /// <summary>The network card each machine holds its own address on. A machine without one does not list its address.</summary>
        public Dictionary<string, string> CardOf { get; } = [];

        /// <summary>What each machine was handed on top of the configuration every machine of its role gets.</summary>
        public Dictionary<string, List<string>> Patches { get; } = [];

        public void Running(string address) => stage[address] = "running";

        /// <summary>A machine that answers with the cluster's credentials and says it is still starting.</summary>
        public void StillStarting(string address) => stage[address] = "booting";

        /// <summary>When set, talosctl cannot produce the cluster's configuration.</summary>
        public bool CannotGenerate { get; set; }

        public void NeverComesUp(string address) => silentAfterApply.Add(address);

        public void Dies(string address) => dead.Add(address);

        public void Revives(string address) => dead.Remove(address);

        public static string MemberIdOf(string address) => $"id{address.Replace(".", "")}";

        public async Task<TalosCommandResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            Asked.Add(arguments);
            AskedWithPatience.Add((arguments, timeout));
            string After(string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];

            if (arguments.Contains("secrets"))
            {
                await File.WriteAllTextAsync(After("--output-file"), SecretsBundle, ct);
                return Ok();
            }

            if (arguments.Contains("config") && arguments.Contains("gen"))
            {
                if (CannotGenerate)
                {
                    return new TalosCommandResult(1, "", "failed to load secrets bundle");
                }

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

            if (arguments.Contains("read") && arguments.Contains(TalosCommands.BootIdFile))
            {
                // A machine has another one of these every time it starts.

                return Ok($"boot-{node}-{boots.GetValueOrDefault(node)}\n");
            }

            if (arguments.Contains("version"))
            {
                return VersionUnreadable.Contains(node)
                    ? Ok("no answer worth the name")
                    : Ok($$"""{ "node": "{{node}}", "spec": { "name": "Talos", "version": "{{VersionOf(node)}}" } }""");
            }

            if (arguments.Contains("upgrade-k8s"))
            {
                bool onlyLook = arguments.Contains("--dry-run");
                KubernetesUpgrades.Add((node, After("--to"), onlyLook));
                string? wrong = onlyLook ? KubernetesLookFails : KubernetesUpgradeFails;

                return wrong is null
                    ? Ok("updating \"kube-apiserver\" to version \"" + After("--to") + "\"\nupgraded\n")
                    : new TalosCommandResult(1, "", "automatically detected the lowest Kubernetes version\n" + wrong);
            }

            if (arguments.Contains("upgrade"))
            {
                string image = After("--image");
                Upgrades.Add((node, image));

                if (NoSuchImage.Contains(image))
                {
                    // As a real machine answered, within a second and without changing anything.
                    return new TalosCommandResult(1, "", $"error pulling upgrade image: error from node {node}: rpc error: code = NotFound desc = error pulling image: failed to pull image \"{image}\": not found");
                }

                if (neverRestarts.Contains(node))
                {
                    return new TalosCommandResult(1, "", $"\"{node}\": unavailable, retrying...\ntimeout waiting for the node to come back");
                }

                // An upgrade is a restart into the new release.

                OnRestart?.Invoke(node);
                boots[node] = boots.GetValueOrDefault(node) + 1;
                Restarts.Add(node);
                lastRestarted = node;

                if (!GoesBackToTheOldRelease.Contains(node))
                {
                    versions[node] = image[(image.LastIndexOf(':') + 1)..];
                }

                if (KubeletCertificateAfterARestart is { } renewed)
                {
                    KubeletCertificateUntil[node] = renewed;
                }

                return Ok($"\"{node}\": post check passed\n");
            }

            if (arguments.Contains("reboot"))
            {
                if (neverRestarts.Contains(node))
                {
                    // It takes the order and nothing more is seen to happen.
                    return Ok();
                }

                OnRestart?.Invoke(node);
                boots[node] = boots.GetValueOrDefault(node) + 1;
                Restarts.Add(node);
                lastRestarted = node;

                if (KubeletCertificateAfterARestart is { } fresh)
                {
                    KubeletCertificateUntil[node] = fresh;
                }

                return Ok();
            }

            if (arguments.Contains("read"))
            {
                // As on a real machine: the certificate the kubelet answers with, then the
                // authority it made up to sign it, in one file.

                string theirs = CertificateUntil(KubeletCertificateUntil.GetValueOrDefault(node, BornWith));
                return Ok(KubeletCertificateUnreadable.Contains(node) ? "not a certificate" : theirs + theirs);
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

                if (node == lastRestarted && StaysStartingAfterARestartFor-- > 0)
                {
                    // Up far enough to answer, not far enough to run anything yet.
                    current = "booting";
                }

                return Ok($$"""{ "node": "{{node}}", "spec": { "stage": "{{current}}", "status": { "ready": true, "unmetConditions": [] } } }""");
            }

            if (arguments.Contains("addresses"))
            {
                // One document per address, one after the other, the way talosctl prints them.

                return Ok(
                    """{ "spec": { "address": "127.0.0.1/8", "linkName": "lo" } }""" + "\n"
                    + (CardOf.TryGetValue(node, out string? card) ? $$"""{ "spec": { "address": "{{node}}/24", "linkName": "{{card}}" } }""" : ""));
            }

            if (arguments.Contains("apply-config"))
            {
                Patches[node] = arguments.Where((_, i) => i > 0 && arguments[i - 1] == "--config-patch").ToList();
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
                await File.WriteAllTextAsync(arguments[arguments.ToList().IndexOf("kubeconfig") + 1], KubeconfigUntil(HandsOutKubeconfigsUntil), ct);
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
                bool stillStarting = lastRestarted is not null && EtcdStaysDownAfterARestartFor-- > 0;

                string rows = string.Join("\n", node.Split(',').Where(a => !dead.Contains(a) && etcd.Contains(a) && !(stillStarting && a == lastRestarted)).Select(a =>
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

    public Task DeleteAsync(Guid tenantId, Guid storageLinkId, string key, CancellationToken ct = default)
    {
        Objects.RemoveAll(o => o.Link == storageLinkId && o.Key == key);
        return Task.CompletedTask;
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

/// <summary>Linux machines that never answer, for tests that are not about them.</summary>
internal sealed class SilentMachines : IMachineShell
{
    public Task<ShellAnswer> RunAsync(SshMachine machine, string script, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult(ShellAnswer.Unreachable("no such machine"));

    public Task<ShellAnswer> DownloadAsync(SshMachine machine, string remotePath, string localFile, CancellationToken ct) =>
        Task.FromResult(ShellAnswer.Unreachable("no such machine"));

    public Task<ShellAnswer> UploadAsync(SshMachine machine, string localFile, string remotePath, CancellationToken ct) =>
        Task.FromResult(ShellAnswer.Unreachable("no such machine"));
}
