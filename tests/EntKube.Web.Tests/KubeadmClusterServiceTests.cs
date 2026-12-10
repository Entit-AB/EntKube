using System.Text;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Building a kubeadm cluster from Linux machines an operator adds by address, and changing
/// which machines it is made of afterwards.
///
/// <para>The machines here are pretend: <see cref="PretendLinux"/> answers EntKube's scripts
/// the way Ubuntu 24.04 machines with Kubernetes 1.37.3 were seen to, and records what it was
/// asked. So these tests show what EntKube decides and in which order it asks. Whether the
/// scripts do what they say was checked against real machines, not here.</para>
/// </summary>
public class KubeadmClusterServiceTests : IDisposable
{
    private static readonly byte[] RootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private const string SshKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAA-not-a-real-key\n-----END OPENSSH PRIVATE KEY-----\n";

    private readonly InterceptingTestDb testDb = new(RootKey);
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly PretendLinux machines = new();
    private readonly InMemorySnapshotStore store = new();
    private readonly Guid storageLinkId = Guid.NewGuid();
    private string? podNetworkFails;
    private int podNetworksInstalled;

    public KubeadmClusterServiceTests()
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

    private KubeadmClusterService Build() =>
        new KubeadmClusterService(testDb.Factory, testDb.CreateVaultService(), machines, store, InstallPodNetwork,
            NullLogger<KubeadmClusterService>.Instance, TalosPacing.Immediate);

    private Task<string?> InstallPodNetwork(Guid tenant, Guid cluster, CancellationToken ct)
    {
        podNetworksInstalled++;
        return Task.FromResult(podNetworkFails);
    }

    private NewKubeadmCluster Request(
        int controlPlanes = 3, string address = "10.0.0.21", string? fingerprint = null, string endpoint = "https://10.0.0.10:6443") =>
        new NewKubeadmCluster(environmentId, "rack-one", endpoint, "1.37.3", controlPlanes,
            FirstMachineAddress: address, FirstMachineFingerprint: fingerprint, RegistryMirrors: [],
            SshUser: "ops", SshPort: 22, SshPrivateKey: SshKey);

    /// <summary>
    /// Create a cluster on 10.0.0.21 and return its id, for the tests about what comes after.
    /// It has somewhere to keep snapshots unless the test is about not having that.
    /// </summary>
    private async Task<Guid> ACluster(int controlPlanes = 3, bool withSnapshotDestination = true, string endpoint = "https://10.0.0.10:6443")
    {
        machines.Fresh("10.0.0.21");
        BareMetalOutcome created = await Build().CreateAsync(tenantId, Request(controlPlanes, endpoint: endpoint));
        created.Succeeded.Should().BeTrue(created.Message);

        if (withSnapshotDestination)
        {
            using ApplicationDbContext db = testDb.CreateContext();
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == created.ClusterId);
            stored.SnapshotStorageLinkId = storageLinkId;
            await db.SaveChangesAsync();
        }

        machines.Asked.Clear();
        return created.ClusterId!.Value;
    }

    /// <summary>A cluster whose control plane is 10.0.0.21, .22 and .23.</summary>
    private async Task<Guid> AClusterOfThree()
    {
        Guid clusterId = await ACluster();

        foreach (string address in new[] { "10.0.0.22", "10.0.0.23" })
        {
            machines.Fresh(address);
            BareMetalOutcome added = await Build().AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, fingerprint: null);
            added.Succeeded.Should().BeTrue(added.Message);
        }

        machines.Asked.Clear();
        store.Objects.Clear();
        return clusterId;
    }

    private async Task<BareMetalCluster> Stored(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.Include(b => b.Machines).Include(b => b.Cluster).SingleAsync(b => b.ClusterId == clusterId);
    }

    private IEnumerable<string> StepsOn(string address) =>
        machines.Asked.Where(a => a.Address == address).Select(a => a.Step);

    // ──────── Creating a cluster ────────

    [Fact]
    public async Task Create_OnAUsableMachine_EndsWithARegisteredKubeadmClusterAndItsFirstControlPlane()
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert — a cluster like any other: a row, a kubeconfig in the vault, ready for a blueprint.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.Base.Should().Be(BareMetalBase.Kubeadm);
        stored.SshUser.Should().Be("ops");
        stored.Cluster.ProvisioningStatus.Should().Be(ClusterProvisioningStatus.Provisioned);
        stored.Cluster.KubeconfigSecretId.Should().NotBeNull();
        stored.ChangeInProgress.Should().BeNull("the creation is over");

        BareMetalMachine first = stored.Machines.Should().ContainSingle().Subject;
        first.State.Should().Be(BareMetalMachineState.Member);
        first.NodeName.Should().Be("node-21");
        first.Fingerprint.Should().Be(PretendLinux.FingerprintOf("10.0.0.21"), "the host key it showed the first time is the one it must show from now on");
    }

    [Fact]
    public async Task Create_PreparesTheMachineBeforeStartingTheControlPlane_AndLooksBeforeEither()
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        await Build().CreateAsync(tenantId, Request());

        // Assert
        StepsOn("10.0.0.21").Should().ContainInOrder("probe", "prepare", "init", "read-identity", "read-kubeconfig");
        machines.Asked.Count(a => a.Step == "init").Should().Be(1);
    }

    [Fact]
    public async Task Create_KeepsTheClustersKeysInTheVault_AndTheSshKeyOutOfEveryScript()
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert — what the cluster cannot be rebuilt without is in the vault.
        VaultService vault = testDb.CreateVaultService();
        Guid clusterId = outcome.ClusterId!.Value;
        (await vault.GetClusterSecretValueAsync(tenantId, clusterId, KubeadmClusterService.SshKeyName)).Should().Be(SshKey);
        (await vault.GetClusterSecretValueAsync(tenantId, clusterId, KubeadmClusterService.IdentityName)).Should().Be(PretendLinux.Identity);

        string? encryptionKey = await vault.GetClusterSecretValueAsync(tenantId, clusterId, KubeadmClusterService.EncryptionKeyName);
        Convert.FromBase64String(encryptionKey!).Should().HaveCount(32);
        machines.Asked.Single(a => a.Step == "init").Script.Should().Contain($"secret: {encryptionKey}");

        // The SSH key opens every machine of the cluster. It is used to sign in and never written anywhere.
        machines.Asked.Should().NotContain(a => a.Script.Contains("not-a-real-key"));
        machines.Asked.Should().OnlyContain(a => a.Machine.PrivateKey == SshKey);
    }

    [Fact]
    public async Task Create_AfterTheFirstLook_SignsInOnlyToTheMachineThatShowedThatHostKey()
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        await Build().CreateAsync(tenantId, Request());

        // Assert — the first look has nothing to compare with; everything after it does.
        machines.Asked[0].Machine.Fingerprint.Should().BeNull();
        machines.Asked.Skip(1).Should().OnlyContain(a => a.Machine.Fingerprint == PretendLinux.FingerprintOf("10.0.0.21"));
    }

    [Fact]
    public async Task Create_WhenTheMachineShowsAnotherHostKeyThanTheOperatorGave_IsRefusedAndWritesNothing()
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request(fingerprint: "SHA256:what-the-operator-read-off-the-console"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21");
        StepsOn("10.0.0.21").Should().BeEmpty("nothing is sent to a machine that is not the one the operator meant");

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BareMetalClusters.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Create_OnAMachineThatAlreadyBelongsToACluster_IsRefusedAndTheMachineIsNotTouched()
    {
        // Arrange
        machines.Fresh("10.0.0.21").InACluster = true;

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("already belongs to a Kubernetes cluster");
        StepsOn("10.0.0.21").Should().Equal("probe");

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.KubernetesClusters.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Create_WhenEntKubeCannotSignIn_SaysWhatToCheck()
    {
        // Arrange — nothing answers on the address.

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("SSH on port 22 for ops");
        outcome.Message.Should().Contain("become root without a password");
    }

    [Theory]
    [InlineData("node-21.example.com", "IP address")]
    [InlineData("10.0.0.21; reboot", "IP address")]
    public async Task Create_WithSomethingElseThanAnAddress_IsRefusedBeforeAnyMachineIsAsked(string address, string expected)
    {
        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request(address: address));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain(expected);
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_WithoutAPrivateKey_IsRefused()
    {
        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request() with { SshPrivateKey = "ssh-ed25519 AAAAC3Nz the-public-half" });

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("private key");
    }

    [Fact]
    public async Task Create_WhenKubeadmFails_KeepsTheRecordMarkedFailedWithWhatKubeadmSaid()
    {
        // Arrange
        machines.Fresh("10.0.0.21");
        machines.FailStep("init", "[ERROR Port-6443]: Port 6443 is in use");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("Port 6443 is in use");
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.Cluster.ProvisioningStatus.Should().Be(ClusterProvisioningStatus.Failed);
        stored.ChangeInProgress.Should().BeNull("a failed creation must not lock the cluster for good");
        stored.Machines.Single().LastError.Should().Contain("Port 6443 is in use");
        podNetworksInstalled.Should().Be(0);
    }

    [Fact]
    public async Task Create_GivesTheClusterItsPodNetwork()
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        await Build().CreateAsync(tenantId, Request());

        // Assert
        podNetworksInstalled.Should().Be(1);
    }

    [Fact]
    public async Task Create_WhenThePodNetworkCannotBeInstalled_TheClusterIsStillUpAndTheOperatorIsTold()
    {
        // Arrange
        machines.Fresh("10.0.0.21");
        podNetworkFails = "the chart repository did not answer";

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request());

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("the chart repository did not answer");
        outcome.Message.Should().Contain("Cilium");
        (await Stored(outcome.ClusterId!.Value)).Cluster.ProvisioningStatus.Should().Be(ClusterProvisioningStatus.Provisioned);
    }

    // ──────── Adding a machine ────────

    [Fact]
    public async Task AddWorker_JoinsWithATokenMadeByAControlPlane_AndIsNeverGivenTheClustersKeys()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Fresh("10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        StepsOn("10.0.0.21").Should().Equal("join-material");
        StepsOn("10.0.0.31").Should().Equal("probe", "prepare", "join");

        string join = machines.Asked.Single(a => a.Step == "join").Script;
        join.Should().Contain($"token: \"{PretendLinux.Token}\"");
        join.Should().NotContain("secretbox");
        join.Should().NotContain("certificateKey");

        BareMetalMachine worker = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.31");
        worker.State.Should().Be(BareMetalMachineState.Member);
        worker.NodeName.Should().Be("node-31");
        store.Objects.Should().BeEmpty("a worker holds no seat in etcd, so nothing needs protecting");
    }

    [Fact]
    public async Task AddControlPlane_StoresASnapshotFirst_ThenJoinsWithTheClustersEncryptionKey()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Fresh("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, fingerprint: null);

        // Assert — the copy of etcd is safe before the newcomer is even prepared.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        store.Objects.Should().ContainSingle();
        machines.Asked.Select(a => a.Step).Should().ContainInOrder("snapshot", "prepare", "join-material", "join");

        string? encryptionKey = await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, clusterId, KubeadmClusterService.EncryptionKeyName);
        string join = machines.Asked.Single(a => a.Step == "join").Script;
        join.Should().Contain($"secret: {encryptionKey}", "a control plane with another key could not read what the first one wrote");
        join.Should().Contain($"certificateKey: \"{PretendLinux.CertificateKey}\"");

        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Should().OnlyContain(m => m.State == BareMetalMachineState.Member);
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task AddControlPlane_WithNowhereToKeepSnapshots_IsRefusedAndTheMachineIsLeftAlone()
    {
        // Arrange
        Guid clusterId = await ACluster(withSnapshotDestination: false);
        machines.Fresh("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, fingerprint: null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("nowhere to keep snapshots");
        StepsOn("10.0.0.22").Should().Equal("probe");
        (await Stored(clusterId)).Machines.Should().ContainSingle();
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task AddControlPlane_WhenTheOperatorSaysSo_GoesOnWithoutASnapshot()
    {
        // Arrange
        Guid clusterId = await ACluster(withSnapshotDestination: false);
        machines.Fresh("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(
            tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, fingerprint: null, withoutSnapshot: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Should().NotContain(a => a.Step == "snapshot");
    }

    [Fact]
    public async Task AddControlPlane_WhileOneIsNotAnswering_IsRefused()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.IntendedControlPlanes = 5;
            await db.SaveChangesAsync();
        }

        machines.Dies("10.0.0.23");
        machines.Fresh("10.0.0.24");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.24", BareMetalMachineRole.ControlPlane, fingerprint: null);

        // Assert — a dead member leaves before a new one comes.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("node-23 is not answering");
        StepsOn("10.0.0.24").Should().Equal("probe");
    }

    [Fact]
    public async Task AddMachine_WhenJoiningFails_IsKeptAsFailedWithWhatKubeadmSaid()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Fresh("10.0.0.31");
        machines.FailStep("join", "error execution phase kubelet-wait-bootstrap");

        // Act
        BareMetalOutcome outcome = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        BareMetalMachine worker = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.31");
        worker.State.Should().Be(BareMetalMachineState.Failed);
        worker.LastError.Should().Contain("kubelet-wait-bootstrap");
    }

    // ──────── Removing a machine ────────

    [Fact]
    public async Task RemoveWorker_MovesItsWorkloadsWipesItAndTakesItOffTheListOfNodes()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Fresh("10.0.0.31");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);
        Guid workerId = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.31").Id;
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, workerId);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Select(a => (a.Address, a.Step)).Should().Equal(
            ("10.0.0.21", "drain"), ("10.0.0.31", "reset"), ("10.0.0.21", "delete-node"));
        machines.Asked.First(a => a.Step == "drain").Script.Should().Contain("kubectl drain node-31 ");
        (await Stored(clusterId)).Machines.Should().ContainSingle();
    }

    [Fact]
    public async Task RemoveDeadControlPlane_TakesItsSeatAwayThroughALivingOne()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.Dies("10.0.0.23");
        Guid deadId = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, deadId);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Single(a => a.Step == "etcd-remove-member").Address.Should().NotBe("10.0.0.23");
        machines.EtcdAddresses.Should().BeEquivalentTo("10.0.0.21", "10.0.0.22");
        store.Objects.Should().ContainSingle("the copy of etcd is stored before its membership changes");
        (await Stored(clusterId)).Machines.Select(m => m.Address).Should().BeEquivalentTo("10.0.0.21", "10.0.0.22");
    }

    [Fact]
    public async Task RemoveHealthyControlPlane_IsWipedOnlyAfterItsSeatIsGone()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        Guid leavingId = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, leavingId);

        // Assert — a machine that was wiped while etcd still counted it would be a dead member.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        List<string> steps = machines.Asked.Select(a => a.Step).ToList();
        steps.Should().ContainInOrder("snapshot", "drain", "etcd-remove-member", "reset", "delete-node");
        machines.Asked.Single(a => a.Step == "reset").Address.Should().Be("10.0.0.23");
        machines.Asked.Single(a => a.Step == "etcd-remove-member").Address.Should().NotBe("10.0.0.23", "a machine is not left to give up its own seat");
        outcome.Message.Should().Contain("cannot lose a single machine", "two control planes survive nothing");
    }

    [Fact]
    public async Task RemoveControlPlane_WhenTheSeatCannotBeTakenAway_LeavesTheMachineAlone()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.FailStep("etcd-remove-member", "etcdserver: unhealthy cluster");
        Guid leavingId = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.23").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, leavingId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("unhealthy cluster");
        machines.Asked.Should().NotContain(a => a.Step == "reset");
        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Should().HaveCount(3);
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RemoveControlPlane_ThatIsTheClustersApiAddress_IsRefused()
    {
        // Arrange — the cluster's API address is its first machine's own.
        Guid clusterId = await ACluster(endpoint: "https://10.0.0.21:6443");
        machines.Fresh("10.0.0.22");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, fingerprint: null);
        Guid firstId = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.21").Id;
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, firstId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("API address");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task RemoveTheLastControlPlane_IsRefused()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        Guid onlyId = (await Stored(clusterId)).Machines.Single().Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, onlyId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("last control plane");
        machines.Asked.Should().NotContain(a => a.Step == "reset");
    }

    // ──────── Snapshots ────────

    [Fact]
    public async Task TakeSnapshot_StoresASealedCopy_AndRemovesThePlainOneFromTheMachine()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await Build().TakeSnapshotAsync(tenantId, clusterId);

        // Assert — the plain copy holds every Secret of the cluster.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        (_, _, byte[] bytes) = store.Objects.Should().ContainSingle().Subject;
        Encoding.Latin1.GetString(bytes).Should().NotContain(PretendLinux.EtcdDatabase);
        StepsOn("10.0.0.21").Should().ContainInOrder("snapshot", "close-transfer");
        machines.Downloaded.Should().Equal(KubeadmScripts.TransferredSnapshot);

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.EtcdSnapshots.SingleAsync()).Reason.Should().Be("asked for by an operator");
    }

    [Fact]
    public async Task TakeSnapshot_WhenTheCopyCannotBeFetched_SaysSoAndStillRemovesItFromTheMachine()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.DownloadsFail = true;

        // Act
        BareMetalOutcome outcome = await Build().TakeSnapshotAsync(tenantId, clusterId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("could not be fetched");
        StepsOn("10.0.0.21").Should().Contain("close-transfer");
        store.Objects.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    // ──────── Rebuilding from a snapshot ────────

    [Fact]
    public async Task Restore_WhileEtcdStillWorks_IsRefused()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        await Build().TakeSnapshotAsync(tenantId, clusterId);
        Guid snapshotId;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            snapshotId = (await db.EtcdSnapshots.SingleAsync(s => s.Reason == "asked for by an operator")).Id;
        }

        machines.Dies("10.0.0.23");
        machines.Asked.Clear();

        // Act — two of three still answer, so etcd can agree.
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.21", fingerprint: null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("still working");
        machines.Asked.Should().NotContain(a => a.Step == "reset");
    }

    [Fact]
    public async Task Restore_RebuildsTheControlPlaneOnOneMachine_AsTheSameCluster()
    {
        // Arrange — a snapshot exists, then two of three control planes are lost.
        Guid clusterId = await AClusterOfThree();
        await Build().TakeSnapshotAsync(tenantId, clusterId);
        Guid snapshotId;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            snapshotId = (await db.EtcdSnapshots.SingleAsync(s => s.Reason == "asked for by an operator")).Id;
        }

        machines.Dies("10.0.0.22");
        machines.Dies("10.0.0.23");
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.21", fingerprint: null);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        StepsOn("10.0.0.21").Should().ContainInOrder("reset", "prepare", "open-transfer", "rebuild", "read-kubeconfig");
        machines.Uploaded.Should().Be(PretendLinux.EtcdDatabase, "what reaches the machine is the opened snapshot");

        // The same certificate authorities and the same encryption key: the workers still know
        // the cluster, and the restored Secrets can be read.
        string? encryptionKey = await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, clusterId, KubeadmClusterService.EncryptionKeyName);
        string rebuild = machines.Asked.Single(a => a.Step == "rebuild").Script;
        rebuild.Should().Contain(PretendLinux.Identity);
        rebuild.Should().Contain($"secret: {encryptionKey}");

        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Should().ContainSingle().Which.Address.Should().Be("10.0.0.21");
        stored.Machines.Single().State.Should().Be(BareMetalMachineState.Member);
        stored.ChangeInProgress.Should().BeNull();
        outcome.Message.Should().Contain("10.0.0.22, 10.0.0.23");
        outcome.Message.Should().Contain("Not wiped");
    }

    [Fact]
    public async Task Restore_WhenTheSnapshotCannotBeOpened_ChangesNoMachine()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        await Build().TakeSnapshotAsync(tenantId, clusterId);
        Guid snapshotId;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            snapshotId = (await db.EtcdSnapshots.SingleAsync(s => s.Reason == "asked for by an operator")).Id;
        }

        store.Objects.Clear();
        machines.Dies("10.0.0.22");
        machines.Dies("10.0.0.23");
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RestoreAsync(tenantId, clusterId, snapshotId, "10.0.0.21", fingerprint: null);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        machines.Asked.Should().NotContain(a => a.Step == "reset");
        (await Stored(clusterId)).Machines.Should().HaveCount(3);
    }

    // ──────── Taking a whole cluster down ────────

    [Fact]
    public async Task Decommission_TakesTheClusterOffEveryMachine_WorkersFirst()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Fresh("10.0.0.31");
        await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().DecommissionAsync(tenantId, clusterId);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Where(a => a.Step == "reset").Select(a => a.Address).Should().Equal("10.0.0.31", "10.0.0.21");
        machines.Asked.Select(a => a.Step).Should().ContainInOrder("snapshot", "reset");
        (await Stored(clusterId)).Machines.Should().BeEmpty();
    }

    // ──────── One door for both kinds of cluster ────────

    [Fact]
    public async Task TheSharedDoor_SendsAKubeadmClustersRequestsOverSsh_NotToTalos()
    {
        // Arrange
        Guid clusterId = await ACluster();
        List<IReadOnlyList<string>> talosAsked = [];

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, testDb.CreateVaultService(),
            (arguments, _, _) =>
            {
                talosAsked.Add(arguments);
                return Task.FromResult(new TalosCommandResult(1, "", "not a Talos machine"));
            },
            store, (_, _, _, _) => Task.FromResult<string?>(null),
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

        BareMetalClusters door = new BareMetalClusters(talos, Build(), Essentials());

        // Act
        BareMetalOutcome snapshot = await door.TakeSnapshotAsync(tenantId, clusterId);
        ControlPlaneView view = await door.ObserveControlPlaneAsync(tenantId, clusterId);

        // Assert
        snapshot.Succeeded.Should().BeTrue(snapshot.Message);
        view.Members.Should().ContainSingle().Which.Address.Should().Be("10.0.0.21");
        talosAsked.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherTenantsCluster_IsNotFound()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await Build().TakeSnapshotAsync(Guid.NewGuid(), clusterId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not found");
        machines.Asked.Should().BeEmpty();
    }

    // ──────── The shared API address ────────

    [Fact]
    public async Task Create_WithASharedApiAddress_HasTheFirstControlPlaneAnnounceIt_AndEveryLaterOneToo()
    {
        // Arrange — the operator set 10.0.0.10 aside for the cluster.
        machines.Fresh("10.0.0.21");
        machines.Fresh("10.0.0.22");
        machines.Fresh("10.0.0.31");

        // Act
        BareMetalOutcome created = await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true });
        Guid clusterId = created.ClusterId!.Value;
        BareMetalOutcome controlPlane = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.22", BareMetalMachineRole.ControlPlane, null, withoutSnapshot: true);
        BareMetalOutcome worker = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null);

        // Assert — remembered with the cluster, so every later control plane is told the same.
        created.Succeeded.Should().BeTrue(created.Message);
        controlPlane.Succeeded.Should().BeTrue(controlPlane.Message);
        worker.Succeeded.Should().BeTrue(worker.Message);
        (await Stored(clusterId)).SharedApiAddress.Should().BeTrue();

        machines.Asked.Single(a => a.Step == "init").Script.Should().Contain("--address 10.0.0.10 --controlplane --arp");
        machines.Asked.Single(a => a.Step == "join" && a.Address == "10.0.0.22").Script.Should().Contain("--address 10.0.0.10 --controlplane --arp");
        machines.Asked.Single(a => a.Step == "join" && a.Address == "10.0.0.31").Script.Should().NotContain("kube-vip");
    }

    [Fact]
    public async Task Create_WithoutASharedApiAddress_AnnouncesNothing()
    {
        // The site's own load balancer answers there. A second announcer would fight it.
        machines.Fresh("10.0.0.21");

        BareMetalOutcome created = await Build().CreateAsync(tenantId, Request());

        created.Succeeded.Should().BeTrue(created.Message);
        (await Stored(created.ClusterId!.Value)).SharedApiAddress.Should().BeFalse();
        machines.Asked.Single(a => a.Step == "init").Script.Should().NotContain("kube-vip");
    }

    [Theory]
    [InlineData("https://10.0.0.21:6443", "first machine's own")]
    [InlineData("https://10.0.0.10:8443", "port 6443")]
    public async Task Create_WithASharedApiAddressTheControlPlanesCannotShare_IsRefusedBeforeAnyMachineIsTouched(string endpoint, string because)
    {
        // Arrange
        machines.Fresh("10.0.0.21");

        // Act
        BareMetalOutcome outcome = await Build().CreateAsync(tenantId, Request(endpoint: endpoint) with { SharedApiAddress = true });

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain(because);
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task AddMachine_AtTheSharedApiAddressItself_IsRefusedBeforeEntKubeSignsInThere()
    {
        // Arrange — signing in at the shared address would reach one of the cluster's own
        // control planes, and EntKube would prepare and join a machine that is already in.
        machines.Fresh("10.0.0.21");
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
    public async Task RemoveMachine_FromAClusterWithASharedApiAddress_TakesTheAddressOffTheMachineThatLeaves()
    {
        // Arrange
        machines.Fresh("10.0.0.21");
        machines.Fresh("10.0.0.31");
        Guid clusterId = (await Build().CreateAsync(tenantId, Request() with { SharedApiAddress = true })).ClusterId!.Value;
        (await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, null)).Succeeded.Should().BeTrue();
        Guid workerId = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.31").Id;

        // Act
        BareMetalOutcome outcome = await Build().RemoveMachineAsync(tenantId, clusterId, workerId);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Single(a => a.Step == "reset").Script.Should().Contain("ip addr del 10.0.0.10/32");
    }

    // ──────── Load balancer and volumes, chosen once when the cluster is created ────────

    private BareMetalEssentialsInstaller Essentials() =>
        new BareMetalEssentialsInstaller(testDb.Factory, new ClusterBlueprintService(testDb.Factory));

    /// <summary>The door the pages use, with the kubeadm service behind it and a Talos service nobody reaches.</summary>
    private BareMetalClusters Door()
    {
        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, testDb.CreateVaultService(),
            (_, _, _) => Task.FromResult(new TalosCommandResult(1, "", "not a Talos machine")),
            store, (_, _, _, _) => Task.FromResult<string?>(null),
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

        return new BareMetalClusters(talos, Build(), Essentials());
    }

    private async Task<List<string>> QueuedComponents(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        List<Guid> runs = await db.BootstrapRuns.Where(r => r.ClusterId == clusterId).Select(r => r.Id).ToListAsync();
        return await db.BootstrapStepRuns.Where(s => runs.Contains(s.BootstrapRunId)).OrderBy(s => s.Order).Select(s => s.Key).ToListAsync();
    }

    [Fact]
    public async Task Create_WithAddressesAndVolumes_OnAClusterThatRunsWorkloadsEverywhere_StartsInstallingThemAtOnce()
    {
        // Arrange — one machine that is control plane and worker at once.
        machines.Fresh("10.0.0.21");
        NewKubeadmCluster request = Request(controlPlanes: 1) with
        {
            WorkloadsOnControlPlanes = true, ServiceAddresses = "10.0.0.200-10.0.0.210", Volumes = BareMetalStorage.LocalVolumes
        };

        // Act
        BareMetalOutcome outcome = await Door().CreateAsync(tenantId, request);

        // Assert — the operator was asked once and is told what is happening.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        BareMetalCluster stored = await Stored(outcome.ClusterId!.Value);
        stored.ServiceAddresses.Should().Be("10.0.0.200-10.0.0.210");
        stored.Volumes.Should().Be(BareMetalStorage.LocalVolumes);
        stored.EssentialsStartedAt.Should().NotBeNull();
        (await QueuedComponents(stored.ClusterId)).Should().Equal("metallb", "metallb-address-pool", "local-path-provisioner");
        outcome.Message.Should().Contain("load balancer");
    }

    [Fact]
    public async Task Create_WithAddressesThatIncludeTheMachineItself_IsRefusedBeforeTheMachineIsAsked()
    {
        // Arrange
        machines.Fresh("10.0.0.21");
        NewKubeadmCluster request = Request() with { ServiceAddresses = "10.0.0.20-10.0.0.30", Volumes = BareMetalStorage.LocalVolumes };

        // Act
        BareMetalOutcome outcome = await Door().CreateAsync(tenantId, request);

        // Assert — a pool that answered for a machine would take the machine off the network.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TheFirstWorker_OfAClusterWhoseControlPlanesKeepWorkloadsOff_IsWhatStartsTheInstall()
    {
        // Arrange — created with a plan, but nothing can run a pod yet.
        machines.Fresh("10.0.0.21");
        NewKubeadmCluster request = Request() with { ServiceAddresses = "10.0.0.200-10.0.0.210", Volumes = BareMetalStorage.Replicated };
        BareMetalOutcome created = await Door().CreateAsync(tenantId, request);
        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;
        (await QueuedComponents(clusterId)).Should().BeEmpty("no machine can run workloads yet");
        created.Message.Should().Contain("first worker");

        // Act
        machines.Fresh("10.0.0.31");
        BareMetalOutcome added = await Door().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);

        // Assert
        added.Succeeded.Should().BeTrue(added.Message);
        (await QueuedComponents(clusterId)).Should().Equal("metallb", "metallb-address-pool", "longhorn");
        added.Message.Should().Contain("load balancer");
    }

    [Fact]
    public async Task AMachineThatCouldNotBeAdded_StartsNothing()
    {
        // Arrange
        machines.Fresh("10.0.0.21");
        NewKubeadmCluster request = Request() with { ServiceAddresses = "10.0.0.200-10.0.0.210", Volumes = BareMetalStorage.LocalVolumes };
        Guid clusterId = (await Door().CreateAsync(tenantId, request)).ClusterId!.Value;

        // Act — nothing answers on that address.
        BareMetalOutcome added = await Door().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);

        // Assert
        added.Succeeded.Should().BeFalse();
        (await QueuedComponents(clusterId)).Should().BeEmpty();
    }

    // ──────── The pretend machines ────────

    /// <summary>One pretend Linux machine.</summary>
    private sealed class Linux(string address)
    {
        public string Address { get; } = address;

        public string Hostname { get; } = $"node-{address[(address.LastIndexOf('.') + 1)..]}";

        public bool InACluster { get; set; }

        public bool Dead { get; set; }
    }

    /// <summary>
    /// A rack of pretend Linux machines and the etcd they share. It tells the scripts apart by
    /// the step each one names on its first line, and answers as the real machines did.
    /// </summary>
    private sealed class PretendLinux : IMachineShell
    {
        public const string Identity = "aWRlbnRpdHktb2YtdGhlLWNsdXN0ZXI=";
        public const string Token = "abcdef.0123456789abcdef";
        public const string EtcdDatabase = "etcd-database-with-every-secret-in-the-cluster";
        public static readonly string CertificateKey = new string('c', 64);

        private const string Kubeconfig = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: rack-one
              cluster:
                server: https://10.0.0.10:6443
            contexts:
            - name: kubernetes-admin@rack-one
              context:
                cluster: rack-one
                user: kubernetes-admin
            current-context: kubernetes-admin@rack-one
            users:
            - name: kubernetes-admin
              user:
                token: t
            """;

        private readonly Dictionary<string, Linux> rack = [];
        private readonly List<string> etcd = [];
        private readonly Dictionary<string, string> failing = [];

        public List<(string Address, string Step, string Script, SshMachine Machine)> Asked { get; } = [];

        public List<string> Downloaded { get; } = [];

        public string? Uploaded { get; private set; }

        public bool DownloadsFail { get; set; }

        public IEnumerable<string> EtcdAddresses => etcd;

        public static string FingerprintOf(string address) => $"SHA256:host-key-of-{address}";

        public Linux Fresh(string address) => rack[address] = new Linux(address);

        public void Dies(string address) => rack[address].Dead = true;

        public void FailStep(string step, string error) => failing[step] = error;

        private static string MemberIdOf(string address) => Convert.ToHexString(Encoding.ASCII.GetBytes(address[^2..])).ToLowerInvariant();

        public Task<ShellAnswer> RunAsync(SshMachine machine, string script, TimeSpan timeout, CancellationToken ct)
        {
            if (!rack.TryGetValue(machine.Address, out Linux? linux) || linux.Dead)
            {
                return Task.FromResult(ShellAnswer.Unreachable($"Could not reach {machine.Address}:{machine.Port} over SSH: timed out"));
            }

            string shown = FingerprintOf(machine.Address);

            if (!SshFingerprint.Matches(machine.Fingerprint, shown))
            {
                return Task.FromResult(new ShellAnswer(255, "", $"The machine at {machine.Address} did not show the host key EntKube pinned for it.", shown));
            }

            string step = script.StartsWith("# entkube: ", StringComparison.Ordinal) ? script[11..script.IndexOf('\n')] : "none";
            Asked.Add((machine.Address, step, script, machine));

            if (failing.TryGetValue(step, out string? error))
            {
                return Task.FromResult(new ShellAnswer(1, "", error, shown));
            }

            string output = step switch
            {
                "probe" => $"os=ubuntu\nversion=24.04\nhostname={linux.Hostname}\ncpus=2\nmemory=2972\ncgroup=cgroup2fs\nowns-address=yes\nin-a-cluster={(linux.InACluster ? "yes" : "no")}\n",
                "init" => Init(linux),
                "read-identity" => Identity,
                "read-kubeconfig" => Kubeconfig,
                "join-material" => $"{(script.Contains("upload-certs") ? $"certkey={CertificateKey}\n" : "")}token={Token}\nhash=sha256:{new string('a', 64)}\n",
                "join" => Join(linux, script),
                "etcd-view" => EtcdView(),
                "etcd-remove-member" => RemoveMember(script),
                "rebuild" => Rebuild(linux),
                "reset" => Reset(linux),
                _ => "",
            };

            return Task.FromResult(new ShellAnswer(0, output, "", shown));
        }

        public Task<ShellAnswer> DownloadAsync(SshMachine machine, string remotePath, string localFile, CancellationToken ct)
        {
            if (DownloadsFail)
            {
                return Task.FromResult(ShellAnswer.Unreachable("the connection dropped"));
            }

            Downloaded.Add(remotePath);
            File.WriteAllText(localFile, EtcdDatabase);
            return Task.FromResult(new ShellAnswer(0, "", ""));
        }

        public Task<ShellAnswer> UploadAsync(SshMachine machine, string localFile, string remotePath, CancellationToken ct)
        {
            Uploaded = File.ReadAllText(localFile);
            return Task.FromResult(new ShellAnswer(0, "", ""));
        }

        private string Init(Linux linux)
        {
            linux.InACluster = true;
            etcd.Add(linux.Address);
            return $"initialised={linux.Hostname}\n";
        }

        private string Join(Linux linux, string script)
        {
            linux.InACluster = true;

            if (script.Contains("controlPlane:"))
            {
                etcd.Add(linux.Address);
            }

            return $"joined={linux.Hostname}\n";
        }

        private string EtcdView()
        {
            StringBuilder view = new StringBuilder();

            foreach (string address in etcd)
            {
                view.Append($"{MemberIdOf(address)}, started, {rack[address].Hostname}, https://{address}:2380, https://{address}:2379, false\n");
            }

            IEnumerable<string> health = etcd.Select(address =>
                $"{{\"endpoint\":\"https://{address}:2379\",\"health\":{(rack[address].Dead ? "false" : "true")},\"took\":\"9ms\"}}");

            return view.Append("---\n[").Append(string.Join(",", health)).Append("]\n").ToString();
        }

        private string RemoveMember(string script)
        {
            string id = script.Split('\n').Single(line => line.StartsWith("etcd_do member remove ", StringComparison.Ordinal))["etcd_do member remove ".Length..];
            etcd.RemoveAll(address => MemberIdOf(address) == id);
            return $"Member {id} removed\n";
        }

        private string Rebuild(Linux linux)
        {
            linux.InACluster = true;
            etcd.Clear();
            etcd.Add(linux.Address);
            return $"rebuilt={linux.Hostname}\n";
        }

        private static string Reset(Linux linux)
        {
            linux.InACluster = false;
            return "reset=yes\n";
        }
    }
}
