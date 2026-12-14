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
/// Building a kubeadm cluster from Linux machines an operator adds by address, and changing
/// which machines it is made of afterwards.
///
/// <para>The machines here are pretend: <see cref="PretendLinux"/> answers EntKube's scripts
/// the way Ubuntu 24.04 machines with Kubernetes 1.37.3 were seen to, and records what it was
/// asked. So these tests show what EntKube decides and in which order it asks. Whether the
/// scripts do what they say was checked against real machines, not here.</para>
/// </summary>
public partial class KubeadmClusterServiceTests : IDisposable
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
            EmptyNode, ReopenNode, NullLogger<KubeadmClusterService>.Instance, TalosPacing.Immediate);

    // Moving the work off a machine's node, and opening the node again, are Kubernetes' doing.
    // Here they are written down as they are asked for, with how many restarts had been
    // ordered by then: that is how a test tells "before the restart" from "after".

    private readonly List<(string Address, int RestartsByThen)> nodesEmptied = [];
    private readonly List<(string Address, int RestartsByThen)> nodesReopened = [];
    private NodeEmptied nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: false, Problem: null);
    private string? nodeCannotBeReopened;
    private Action<string>? onNodeReopened;

    private Task<NodeEmptied> EmptyNode(Guid tenant, Guid cluster, string address, CancellationToken ct)
    {
        nodesEmptied.Add((address, machines.Restarts.Count));
        return Task.FromResult(nodeEmptiedAnswer);
    }

    private Task<string?> ReopenNode(Guid tenant, Guid cluster, string address, CancellationToken ct)
    {
        nodesReopened.Add((address, machines.Restarts.Count));
        onNodeReopened?.Invoke(address);
        return Task.FromResult(nodeCannotBeReopened);
    }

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
            store, (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

        BareMetalClusters door = new BareMetalClusters(
            talos, Build(), Essentials(), new RollingRestart(testDb.Factory, talos, Build(), NullLogger<RollingRestart>.Instance));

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

    /// <summary>The Talos side of the shared door. These tests are about kubeadm clusters, so it is never reached.</summary>
    private TalosClusterService NoTalos() =>
        new TalosClusterService(
            testDb.Factory, testDb.CreateVaultService(),
            (_, _, _) => Task.FromResult(new TalosCommandResult(1, "", "not a Talos machine")),
            store, (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

    /// <summary>What works through a restart of all machines, with the kubeadm service behind it.</summary>
    private RollingRestart Rolling() =>
        new RollingRestart(testDb.Factory, NoTalos(), Build(), NullLogger<RollingRestart>.Instance);

    /// <summary>The door the pages use, with the kubeadm service behind it and a Talos service nobody reaches.</summary>
    private BareMetalClusters Door() =>
        new BareMetalClusters(NoTalos(), Build(), Essentials(), Rolling());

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


    // ──────── Certificates ────────

    private static readonly DateTime TheDayItWasBuilt = new DateTime(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);

    /// <summary>The kubeconfig EntKube holds for the cluster, as it is in the vault now.</summary>
    private async Task<KubeconfigBundle> OurKubeconfig(Guid clusterId)
    {
        Guid secretId = (await Stored(clusterId)).Cluster.KubeconfigSecretId!.Value;
        return (await testDb.CreateVaultService().GetKubeconfigBundleByIdAsync(tenantId, secretId))!;
    }

    [Fact]
    public async Task Create_WritesDownWhenTheKubeconfigItKeepsRunsOut()
    {
        // The administrator's kubeconfig carries a certificate that lasts a year. With the
        // day written down, the advisor's warning about credentials covers it like any other.

        // Arrange
        Guid clusterId = await ACluster();

        // Act
        KubeconfigBundle ours = await OurKubeconfig(clusterId);

        // Assert
        ours.ExpiresAt.Should().Be(PretendLinux.BornWith);
    }

    [Fact]
    public async Task LookAtCertificates_WritesDownTheFirstDayAnyControlPlanesCertificatesRunOut_AndChangesNothing()
    {
        // Arrange — the third control plane's certificates run out a month before the others'.
        Guid clusterId = await AClusterOfThree();
        machines.On("10.0.0.23").CertificatesRunOut = PretendLinux.BornWith.AddDays(-30);

        // Act
        DateTime? runsOut = await Build().LookAtCertificatesAsync(tenantId, clusterId, TheDayItWasBuilt);

        // Assert
        runsOut.Should().Be(PretendLinux.BornWith.AddDays(-30));

        BareMetalCluster stored = await Stored(clusterId);
        stored.CertificatesExpireAt.Should().Be(PretendLinux.BornWith.AddDays(-30));
        stored.CertificatesCheckedAt.Should().Be(TheDayItWasBuilt);
        machines.Asked.Select(a => a.Step).Should().OnlyContain(step => step == "certificate-dates");
    }

    [Fact]
    public async Task LookAtCertificates_CountsTheKubeconfigEntKubeKeeps()
    {
        // Every control plane was replaced since EntKube fetched its kubeconfig. The machines'
        // certificates are young; the one EntKube signs in with is not.

        // Arrange
        Guid clusterId = await AClusterOfThree();

        foreach (string address in new[] { "10.0.0.21", "10.0.0.22", "10.0.0.23" })
        {
            machines.On(address).CertificatesRunOut = PretendLinux.BornWith.AddDays(200);
        }

        // Act
        DateTime? runsOut = await Build().LookAtCertificatesAsync(tenantId, clusterId, TheDayItWasBuilt);

        // Assert
        runsOut.Should().Be(PretendLinux.BornWith);
    }

    [Fact]
    public async Task LookAtCertificates_WhenNoControlPlaneAnswers_KeepsWhatItKnew()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await Build().LookAtCertificatesAsync(tenantId, clusterId, TheDayItWasBuilt);
        machines.Dies("10.0.0.21");

        // Act
        DateTime? runsOut = await Build().LookAtCertificatesAsync(tenantId, clusterId, TheDayItWasBuilt.AddDays(5));

        // Assert — not known is not the same as fine, and it is not written down as a look.
        runsOut.Should().BeNull();
        BareMetalCluster stored = await Stored(clusterId);
        stored.CertificatesExpireAt.Should().Be(PretendLinux.BornWith);
        stored.CertificatesCheckedAt.Should().Be(TheDayItWasBuilt);
    }

    [Fact]
    public async Task RenewCertificates_GoesThroughTheControlPlanesOneAfterTheOther_AndLeavesWorkersAlone()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.Fresh("10.0.0.31");
        (await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null)).Succeeded.Should().BeTrue();
        machines.Asked.Clear();

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert — a worker's kubelet renews its own certificate; there is nothing to do on it.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Where(a => a.Step == "renew-certificates").Select(a => a.Address).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23");
        StepsOn("10.0.0.31").Should().BeEmpty();
        outcome.Message.Should().Contain("10.0.0.21, 10.0.0.22, 10.0.0.23").And.Contain("2028-10-20");

        BareMetalCluster stored = await Stored(clusterId);
        stored.CertificatesExpireAt.Should().Be(PretendLinux.RenewedUntil);
        stored.ChangeInProgress.Should().BeNull("the renewal is over");
    }

    [Fact]
    public async Task RenewCertificates_AsksEachControlPlaneAboutItself_NotAboutTheClustersAddress()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();

        // Act
        await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert
        machines.Asked.Single(a => a.Step == "renew-certificates" && a.Address == "10.0.0.22").Script
            .Should().Contain("https://10.0.0.22:6443").And.NotContain("https://10.0.0.10:6443");
    }

    [Fact]
    public async Task RenewCertificates_FetchesANewKubeconfigForEntKube()
    {
        // The kubeconfig EntKube holds carries a certificate from before the renewal. It still
        // works today, and stops on the old day unless it is fetched again.

        // Arrange
        Guid clusterId = await AClusterOfThree();

        // Act
        await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert
        KubeconfigBundle ours = await OurKubeconfig(clusterId);
        ours.ExpiresAt.Should().Be(PretendLinux.RenewedUntil);
        CertificateWatch.KubeconfigRunsOut(ours.ConfigYaml).Should().Be(PretendLinux.RenewedUntil);
    }

    [Fact]
    public async Task RenewCertificates_WhenAControlPlaneDoesNotComeBack_StopsBeforeTheNext()
    {
        // One control plane down is something a cluster of three lives with. Restarting the
        // next one on top of it is how a renewal would take the cluster down.

        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.On("10.0.0.22").ComesBack = false;

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.22").And.Contain("did not answer again");
        machines.Asked.Where(a => a.Step == "renew-certificates").Select(a => a.Address).Should().Equal("10.0.0.21", "10.0.0.22");
        StepsOn("10.0.0.23").Should().BeEmpty("it was left exactly as it was");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task RenewCertificates_OfAControlPlaneThatWasDownAlready_GoesOnToTheOthers()
    {
        // Certificates that have run out are one reason a control plane is down, and new ones
        // are the cure. A machine that was down before we came is no reason to stop.

        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.On("10.0.0.21").ApiAnswers = false;
        machines.On("10.0.0.21").ComesBack = false;

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Where(a => a.Step == "renew-certificates").Select(a => a.Address).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23");
    }

    [Fact]
    public async Task RenewCertificates_PastAControlPlaneThatCannotBeReached_RenewsTheOthersAndNamesIt()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.Dies("10.0.0.22");

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert — not a success, because one control plane still has its old certificates.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21, 10.0.0.23 were renewed").And.Contain("Not renewed: 10.0.0.22 (did not answer)");
        (await OurKubeconfig(clusterId)).ExpiresAt.Should().Be(PretendLinux.RenewedUntil);
    }

    [Fact]
    public async Task RenewCertificates_WhenKubeadmRefusesOnOneMachine_SaysWhyAndKeepsItsOldDayOnRecord()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        machines.FailStep("renew-certificates", "failed to load existing certificate: open /etc/kubernetes/pki/ca.key: no such file");

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert — the day on record is still the old one, so the schedule and the advisor keep counting towards it.
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("ca.key");
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(PretendLinux.BornWith);
    }

    [Fact]
    public async Task RenewCertificates_WhileTheControlPlaneIsBeingChanged_IsRefused()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.ChangeInProgress = "adding control plane 10.0.0.24";
            stored.ChangeStartedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: true, TheDayItWasBuilt);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        machines.Asked.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().Be("adding control plane 10.0.0.24", "the mark is the other change's, not ours to give back");
    }

    [Fact]
    public async Task RenewCertificates_ForTheSchedule_LeavesAControlPlaneWithLongToRunAlone()
    {
        // One machine was away when the others were renewed and has come back with old
        // certificates. Only that one is restarted.

        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.On("10.0.0.21").CertificatesRunOut = PretendLinux.RenewedUntil;
        machines.On("10.0.0.23").CertificatesRunOut = PretendLinux.RenewedUntil;
        DateTime tenMonthsOn = PretendLinux.BornWith.AddDays(-45);

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: false, tenMonthsOn);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Where(a => a.Step == "renew-certificates").Select(a => a.Address).Should().Equal("10.0.0.22");
    }

    [Fact]
    public async Task RenewCertificates_WhenOnlyEntKubesOwnKubeconfigIsDue_FetchesANewOneAndRestartsNothing()
    {
        // Arrange — every control plane is younger than the kubeconfig EntKube fetched long ago.
        Guid clusterId = await AClusterOfThree();

        foreach (string address in new[] { "10.0.0.21", "10.0.0.22", "10.0.0.23" })
        {
            machines.On(address).CertificatesRunOut = PretendLinux.BornWith.AddDays(200);
        }

        DateTime tenMonthsOn = PretendLinux.BornWith.AddDays(-45);

        // Act
        BareMetalOutcome outcome = await Build().RenewCertificatesAsync(tenantId, clusterId, everything: false, tenMonthsOn);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Asked.Should().NotContain(a => a.Step == "renew-certificates");
        (await OurKubeconfig(clusterId)).ExpiresAt.Should().Be(PretendLinux.BornWith.AddDays(200));
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(PretendLinux.BornWith.AddDays(200));
    }

    // ──────── The certificate schedule ────────

    private KubeadmCertificateSchedule Schedule() =>
        new KubeadmCertificateSchedule(testDb.Factory, Build(), NullLogger<KubeadmCertificateSchedule>.Instance);

    [Fact]
    public async Task TheSchedule_LooksOnceADay_WhileTheCertificatesHaveLongToRun()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act — three passes in one day, then one the day after.
        await Schedule().RunOnceAsync(TheDayItWasBuilt);
        await Schedule().RunOnceAsync(TheDayItWasBuilt.AddHours(1));
        await Schedule().RunOnceAsync(TheDayItWasBuilt.AddHours(23));
        int looksOnTheFirstDay = machines.Asked.Count(a => a.Step == "certificate-dates");
        await Schedule().RunOnceAsync(TheDayItWasBuilt.AddHours(25));

        // Assert
        looksOnTheFirstDay.Should().Be(1);
        machines.Asked.Count(a => a.Step == "certificate-dates").Should().Be(2);
        machines.Asked.Should().NotContain(a => a.Step == "renew-certificates");
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(PretendLinux.BornWith);
    }

    [Theory]
    [InlineData(61, false)]
    [InlineData(60, true)]
    [InlineData(3, true)]
    [InlineData(-10, true)]
    public async Task TheSchedule_RenewsWhenSixtyDaysAreLeft(int daysLeft, bool renews)
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act
        await Schedule().RunOnceAsync(PretendLinux.BornWith.AddDays(-daysLeft));

        // Assert
        machines.Asked.Any(a => a.Step == "renew-certificates").Should().Be(renews);
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(renews ? PretendLinux.RenewedUntil : PretendLinux.BornWith);
    }

    [Fact]
    public async Task TheSchedule_WhenARenewalDidNotWork_TriesAgainOnTheNextPass_NotTheNextDay()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);
        DateTime due = PretendLinux.BornWith.AddDays(-50);
        machines.FailStep("renew-certificates", "the disk is full");
        await Schedule().RunOnceAsync(due);
        machines.Mend("renew-certificates");

        // Act — an hour later.
        await Schedule().RunOnceAsync(due.AddHours(1));

        // Assert
        (await Stored(clusterId)).CertificatesExpireAt.Should().Be(PretendLinux.RenewedUntil);
    }

    [Fact]
    public async Task TheSchedule_AfterARenewal_DoesNotRenewAgain()
    {
        // Arrange
        await ACluster(controlPlanes: 1);
        DateTime due = PretendLinux.BornWith.AddDays(-50);

        // Act
        await Schedule().RunOnceAsync(due);
        await Schedule().RunOnceAsync(due.AddHours(1));
        await Schedule().RunOnceAsync(due.AddDays(2));

        // Assert
        machines.Asked.Count(a => a.Step == "renew-certificates").Should().Be(1);
    }

    // ──────── When a person is told ────────

    [Theory]
    [InlineData(31, false)]
    [InlineData(30, true)]
    [InlineData(-1, true)]
    public void CertificateWatch_TellsAPersonWhenThirtyDaysAreLeft(int daysLeft, bool tells)
    {
        // EntKube renews at sixty. At thirty it has failed every hour for a month.

        // Arrange
        DateTime now = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        BareMetalCluster cluster = new BareMetalCluster
        {
            Base = BareMetalBase.Kubeadm, Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.3",
            CertificatesExpireAt = now.AddDays(daysLeft),
        };

        // Act & Assert
        CertificateWatch.NeedsAPerson(cluster, now).Should().Be(tells);
    }

    [Fact]
    public void CertificateWatch_ForAClusterNobodyEverLookedAt_GoesByAYearAfterItWasMade()
    {
        // Arrange — made eleven and a half months ago, and its machines were never reached since.
        DateTime now = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        BareMetalCluster cluster = new BareMetalCluster
        {
            Base = BareMetalBase.Kubeadm, Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.3",
            CreatedAt = now.AddDays(-350),
        };

        // Act & Assert
        CertificateWatch.RunsOut(cluster).Should().Be(now.AddDays(-350).AddYears(1));
        CertificateWatch.NeedsAPerson(cluster, now).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("users:\n- name: admin\n  user:\n    token: t\n")]
    [InlineData("users:\n- name: admin\n  user:\n    client-certificate-data: bm90LWEtY2VydGlmaWNhdGU=\n")]
    public void KubeconfigRunsOut_OfAKubeconfigWithoutACertificate_IsNotKnown(string? kubeconfig)
    {
        CertificateWatch.KubeconfigRunsOut(kubeconfig).Should().BeNull();
    }

    // ──────── The pretend machines ────────

    /// <summary>One pretend Linux machine.</summary>
    // ──────── Restarting a machine ────────

    /// <summary>The three control planes and one worker, 10.0.0.31.</summary>
    private async Task<Guid> AClusterOfThreeAndAWorker()
    {
        Guid clusterId = await AClusterOfThree();
        machines.Fresh("10.0.0.31");
        BareMetalOutcome added = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null);
        added.Succeeded.Should().BeTrue(added.Message);
        machines.Asked.Clear();
        return clusterId;
    }

    private async Task<Guid> MachineAt(Guid clusterId, string address) =>
        (await Stored(clusterId)).Machines.Single(m => m.Address == address).Id;

    [Fact]
    public async Task Restart_OfAWorker_MovesItsWorkFirst_RestartsIt_WaitsForANewStart_AndOpensItsNode()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.31").SilentAfterARestartFor = 2;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert — in that order: the work is moved while the machine is still up, and the
        // node takes work again only when the machine has been seen back.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("10.0.0.31 was restarted and is running again").And.Contain("moved to other machines first");
        machines.Restarts.Should().Equal("10.0.0.31");
        machines.On("10.0.0.31").Starts.Should().Be(2);
        nodesEmptied.Should().Equal(("10.0.0.31", 0));
        nodesReopened.Should().Equal(("10.0.0.31", 1));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull("the restart is over");
    }

    [Fact]
    public async Task Restart_OfAWorker_AsksAControlPlaneWhetherItsNodeIsReady_BeforeItSaysTheMachineIsBack()
    {
        // Arrange — the machine is up long before its node is: the pod network has to start.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.31").NodeReady = false;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 has started again, but Kubernetes does not call its node ready yet");
        machines.Asked.Should().Contain(a => a.Step == "node-is-ready" && a.Address != "10.0.0.31", "Kubernetes is asked through a control plane");
        nodesReopened.Should().Equal(("10.0.0.31", 1));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task Restart_OfAControlPlaneOfThree_WaitsForItsOwnApiServerAndItsEtcd()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.On("10.0.0.22").SilentAfterARestartFor = 1;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.22"));

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Restarts.Should().Equal("10.0.0.22");
        machines.Asked.Last(a => a.Step == "look-at-start").Script.Should().Contain("https://10.0.0.22:6443", "a control plane is asked about its own API server");
        machines.Asked.Select(a => a.Step).Should().ContainInOrder("etcd-view", "look-at-start", "restart", "look-at-start", "etcd-view");
    }

    [Fact]
    public async Task Restart_OfAControlPlane_WhoseApiServerDoesNotAnswerAgain_SaysItHasNotComeBack()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        Guid machineId = await MachineAt(clusterId, "10.0.0.22");
        machines.On("10.0.0.22").ApiAnswers = false;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.22 was told to restart and has not come back yet");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull("a machine that stays away must not lock the cluster");
    }

    [Fact]
    public async Task Restart_OfAControlPlane_WhoseEtcdDoesNotAnswerAgain_SaysSo()
    {
        // Arrange
        Guid clusterId = await AClusterOfThree();
        machines.On("10.0.0.22").EtcdStaysDownAfterARestart = true;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.22"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.22 is running again, but its etcd has not answered yet");
        nodesReopened.Should().Equal(("10.0.0.22", 1));
    }

    [Fact]
    public async Task Restart_OfAControlPlane_WhileAnotherIsDown_IsRefused_AndNothingIsTouched()
    {
        // Arrange — with one of three away, the two that are left need each other to agree.
        Guid clusterId = await AClusterOfThree();
        Guid machineId = await MachineAt(clusterId, "10.0.0.22");
        machines.Dies("10.0.0.23");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("would leave 1 of 3 control planes answering");
        machines.Restarts.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_OfTheControlPlaneThatIsDown_IsRefused_BecauseItCannotBeAsked()
    {
        // Arrange — restarting the one that is away takes nothing from the two that agree,
        // so the rules allow it. But it does not answer, and an order needs somebody to take it.
        Guid clusterId = await AClusterOfThree();
        Guid machineId = await MachineAt(clusterId, "10.0.0.23");
        machines.Dies("10.0.0.23");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.23 does not answer").And.Contain("power switch");
        nodesEmptied.Should().BeEmpty("nothing is moved off a machine that will not be restarted");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task Restart_WhileSomethingElseIsChangingTheCluster_IsRefused_AndTheMarkIsLeftAlone()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        Guid machineId = await MachineAt(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.ChangeInProgress = "adding control plane 10.0.0.24";
            stored.ChangeStartedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("Another change");
        machines.Restarts.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().Be("adding control plane 10.0.0.24", "the mark is the other change's, not ours to give back");
    }

    [Fact]
    public async Task Restart_WhenTheWorkMayNotBeMoved_IsRefused_OpensTheNodeAgain_AndDoesNotRestart()
    {
        // Arrange — a workload said its one pod may not be interrupted.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: false, Problem: "Cannot evict pod as it would violate the pod's disruption budget.");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("could not be moved to other machines, so it was not restarted")
            .And.Contain("disruption budget")
            .And.Contain("restart it without moving anything first");
        machines.Restarts.Should().BeEmpty();
        nodesReopened.Should().Equal(("10.0.0.31", 0));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task Restart_WhenTheNodeWasAlreadyClosed_AndTheWorkMayNotBeMoved_LeavesItClosed()
    {
        // Arrange — somebody closed the node before we came. It is not ours to open.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: true, Problem: "Cannot evict pod as it would violate the pod's disruption budget.");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_OfAMachineWhoseNodeWasAlreadyClosed_RestartsIt_AndLeavesTheNodeClosed()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: true, Problem: null);

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("was left closed");
        machines.Restarts.Should().Equal("10.0.0.31");
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_WithoutMovingTheWork_AsksNothingOfKubernetesBeforehand_AndOpensNothingAfterwards()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"), withoutMovingWork: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().NotContain("moved to other machines");
        machines.Restarts.Should().Equal("10.0.0.31");
        nodesEmptied.Should().BeEmpty();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_OfTheOnlyMachine_MovesNothing_BecauseThereIsNowhereToMoveItTo()
    {
        // Arrange
        Guid clusterId = await ACluster(controlPlanes: 1);

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.21"));

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Restarts.Should().Equal("10.0.0.21");
        nodesEmptied.Should().BeEmpty();
        nodesReopened.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_OfAMachineThatTakesTheOrderAndNeverGoesDown_SaysItHasNotComeBack_AndOpensItsNode()
    {
        // Arrange — it keeps answering with the start it had. "It answers" is not "it is back".
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.31").NeverRestarts = true;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 was told to restart and has not come back yet");
        outcome.Message.Should().NotContain("moved to other machines first", "that sentence belongs to a restart that was seen to finish");
        nodesReopened.Should().Equal(("10.0.0.31", 1));
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
        (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.31").State.Should().Be(BareMetalMachineState.Member, "it was told to restart, not taken out");
    }

    [Fact]
    public async Task Restart_OfAMachineThatDoesNotTakeTheOrder_SaysWhy_AndOpensItsNode()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.FailStep("restart", "Failed to start transient timer unit: Access denied");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31 did not take the order to restart").And.Contain("Access denied");
        nodesReopened.Should().Equal(("10.0.0.31", 0));
    }

    [Fact]
    public async Task Restart_WhenTheNodeCannotBeOpenedAfterwards_StillCountsAsDone_AndSaysTheNodeIsClosed()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        nodeCannotBeReopened = "the cluster's API did not answer";

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("still closed to new work").And.Contain("the cluster's API did not answer").And.Contain("Uncordon");
        nodesReopened.Count.Should().BeGreaterThan(1, "the API can be away for a moment after a restart, so it is asked more than once");
    }

    [Fact]
    public async Task Restart_OfAMachineThatIsNotASettledMember_IsRefused()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        Guid machineId = await MachineAt(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalMachines.SingleAsync(m => m.Id == machineId)).State = BareMetalMachineState.Joining;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not a settled member");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_OfAMachineOfAnotherTenant_FindsNothing()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        Guid machineId = await MachineAt(clusterId, "10.0.0.31");

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(Guid.NewGuid(), clusterId, machineId);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Be("Machine not found in this cluster.");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task TheDoor_HandsARestartOfAKubeadmMachineToTheKubeadmService()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        BareMetalOutcome outcome = await Door().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"), withoutMovingWork: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.Restarts.Should().Equal("10.0.0.31");
        nodesEmptied.Should().BeEmpty("the operator's choice not to move the work is passed on");
    }

    // ──────── Restarting every machine, one at a time ────────

    /// <summary>Three control planes and two workers, 10.0.0.31 and 10.0.0.32, all settled members.</summary>
    private async Task<Guid> AClusterOfFive()
    {
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.Fresh("10.0.0.32");
        BareMetalOutcome added = await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.32", BareMetalMachineRole.Worker, fingerprint: null);
        added.Succeeded.Should().BeTrue(added.Message);
        machines.Asked.Clear();
        return clusterId;
    }

    private async Task<List<string>> StillWaiting(Guid clusterId) =>
        (await Stored(clusterId)).Machines.Where(m => m.RestartQueuedAt is not null).Select(m => m.Address).Order().ToList();

    private async Task SomebodyElseIsChanging(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        BareMetalCluster busy = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
        busy.ChangeInProgress = "adding control plane 10.0.0.24";
        busy.ChangeStartedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task RestartAll_OfAKubeadmCluster_PutsEveryMachineInLine_AndTouchesNoneOfThemYet()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act — asked the way the page asks: through the door for both kinds of cluster.
        BareMetalOutcome outcome = await Door().RestartAllMachinesAsync(tenantId, clusterId, withoutMovingWork: false);

        // Assert — the restarting itself is done in the background, one machine at a time.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("5 machines").And.Contain("one at a time");
        (await StillWaiting(clusterId)).Should().HaveCount(5);
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task PassAfterPass_EveryKubeadmMachineIsRestartedOnce_WorkersFirst_AndThenItSaysSo()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);

        // Act — more passes than machines: the extra ones must find nothing to do.
        for (int pass = 0; pass < 8; pass++)
        {
            await Rolling().RunOnceAsync(TheDayItWasBuilt.AddMinutes(pass));
        }

        // Assert — each machine over SSH, its work moved before and its node opened after.
        machines.Restarts.Should().Equal("10.0.0.31", "10.0.0.32", "10.0.0.21", "10.0.0.22", "10.0.0.23");
        nodesEmptied.Should().Equal(("10.0.0.31", 0), ("10.0.0.32", 1), ("10.0.0.21", 2), ("10.0.0.22", 3), ("10.0.0.23", 4));
        nodesReopened.Should().Equal(("10.0.0.31", 1), ("10.0.0.32", 2), ("10.0.0.21", 3), ("10.0.0.22", 4), ("10.0.0.23", 5));
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull("the run is over");
        stored.RestartAllNote.Should().Contain("Every machine was restarted");
        stored.ChangeInProgress.Should().BeNull();
        (await StillWaiting(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task APass_OverAKubeadmCluster_RestartsOneMachine_AndLeavesTheRestWaiting()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);

        // Act
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

        // Assert
        machines.Restarts.Should().Equal("10.0.0.31");
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23", "10.0.0.32");
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull("four machines are still to come");
    }

    [Fact]
    public async Task APass_OverAKubeadmCluster_PassesOnTheChoiceNotToMoveTheWork()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: true, TheDayItWasBuilt);

        // Act
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

        // Assert
        machines.Restarts.Should().Equal("10.0.0.31");
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task AKubeadmMachineThatCannotBeRestarted_StopsTheWholeRun_AndTheNoteSaysWhereAndWhy()
    {
        // Arrange — the first worker is restarted; the second does not answer.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        machines.Dies("10.0.0.32");

        // Act
        for (int pass = 0; pass < 6; pass++)
        {
            await Rolling().RunOnceAsync(TheDayItWasBuilt.AddMinutes(pass));
        }

        // Assert — nothing after it is touched, least of all the control planes.
        machines.Restarts.Should().Equal("10.0.0.31");
        (await StillWaiting(clusterId)).Should().BeEmpty();
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull();
        stored.RestartAllNote.Should().StartWith("Stopped at 10.0.0.32").And.Contain("does not answer");
        stored.RestartAllNote.Should().Contain("Not restarted: 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    [Fact]
    public async Task AControlPlaneThatDoesNotComeBackWhole_StopsTheRun_BeforeTheNextControlPlaneIsTouched()
    {
        // Arrange — the first control plane restarts, but its etcd stays down. Taking a second
        // one now would leave one of three, and the cluster would stop.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        machines.On("10.0.0.21").EtcdStaysDownAfterARestart = true;

        // Act
        for (int pass = 0; pass < 8; pass++)
        {
            await Rolling().RunOnceAsync(TheDayItWasBuilt.AddMinutes(pass));
        }

        // Assert
        machines.Restarts.Should().Equal("10.0.0.31", "10.0.0.32", "10.0.0.21");
        BareMetalCluster stored = await Stored(clusterId);
        stored.RestartAllStartedAt.Should().BeNull();
        stored.RestartAllNote.Should().StartWith("Stopped at 10.0.0.21").And.Contain("its etcd has not answered yet");
        stored.RestartAllNote.Should().Contain("Not restarted: 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    [Fact]
    public async Task WhileSomethingElseIsChangingAKubeadmCluster_APassWaits_AndTheRunGoesOnAfterwards()
    {
        // Arrange — somebody is adding a machine. That is no failure of the restart.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        await SomebodyElseIsChanging(clusterId);

        // Act
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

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

        await Rolling().RunOnceAsync(TheDayItWasBuilt.AddMinutes(1));
        machines.Restarts.Should().Equal("10.0.0.31");
    }

    [Fact]
    public async Task WhileSomethingElseIsChangingAKubeadmCluster_AControlPlanesTurnWaitsToo()
    {
        // Arrange — only control planes, so the first in line is one. The rules for a control
        // plane say no while another change runs; that "no" is about the moment, not the machine.
        Guid clusterId = await AClusterOfThree();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        await SomebodyElseIsChanging(clusterId);

        // Act
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

        // Assert
        machines.Restarts.Should().BeEmpty();
        (await StillWaiting(clusterId)).Should().HaveCount(3);
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull("the run waits; it has not failed");
    }

    [Fact]
    public async Task AKubeadmMachineWhoseTurnHasAlreadyBeenTaken_IsNotRestartedASecondTime()
    {
        // Arrange — two copies of EntKube run side by side. Both saw 10.0.0.31 first in line;
        // the other copy has restarted it and taken it out of the line since.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        Guid machineId = await MachineAt(clusterId, "10.0.0.31");

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalMachines.SingleAsync(m => m.Id == machineId)).RestartQueuedAt = null;
            await db.SaveChangesAsync();
        }

        // Act — this copy still goes by what it saw.
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, machineId, onlyInItsTurn: true);

        // Assert
        outcome.NothingWasTried.Should().BeTrue();
        machines.Restarts.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task APass_WhoseMachineIsTakenByAnotherCopyOfEntKubeMeanwhile_DoesNotRestartItAgain_AndTheRunGoesOn()
    {
        // Arrange — only control planes, so there is a moment between reading the line and
        // holding the cluster: the look at etcd. In that moment the other copy restarts
        // 10.0.0.21 and takes it out of the line.
        Guid clusterId = await AClusterOfThree();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        Guid first = await MachineAt(clusterId, "10.0.0.21");
        bool taken = false;

        machines.OnStep = step =>
        {
            if (step == "etcd-view" && !taken)
            {
                taken = true;
                using ApplicationDbContext db = testDb.CreateContext();
                db.BareMetalMachines.Single(m => m.Id == first).RestartQueuedAt = null;
                db.SaveChanges();
            }
        };

        // Act
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

        // Assert — nothing was tried, so nothing failed: the next pass takes the next machine.
        taken.Should().BeTrue();
        machines.Restarts.Should().BeEmpty();
        (await Stored(clusterId)).RestartAllStartedAt.Should().NotBeNull();
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.22", "10.0.0.23");

        await Rolling().RunOnceAsync(TheDayItWasBuilt.AddMinutes(1));
        machines.Restarts.Should().Equal("10.0.0.22");
    }

    [Fact]
    public async Task AKubeadmMachineIsOutOfTheLine_BeforeTheClusterIsLetGoOf()
    {
        // Arrange — if the cluster were let go of first, another copy of EntKube could take the
        // same machine in the moment between. So we look while the cluster is still held.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        DateTime? queuedWhileHeld = DateTime.MaxValue;
        string? markWhileLooking = null;

        onNodeReopened = address =>
        {
            using ApplicationDbContext db = testDb.CreateContext();
            queuedWhileHeld = db.BareMetalMachines.Single(m => m.Address == address).RestartQueuedAt;
            markWhileLooking = db.BareMetalClusters.Single(b => b.ClusterId == clusterId).ChangeInProgress;
        };

        // Act
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

        // Assert
        markWhileLooking.Should().Be("restarting 10.0.0.31");
        queuedWhileHeld.Should().BeNull();
    }

    [Fact]
    public async Task RestartingAKubeadmMachineByHand_TakesItOutOfTheLine_SoItIsNotRestartedTwice()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);

        // Act — the operator restarts the last control plane themselves, out of turn.
        BareMetalOutcome byHand = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.23"));

        // Assert
        byHand.Succeeded.Should().BeTrue(byHand.Message);
        (await StillWaiting(clusterId)).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.31", "10.0.0.32");
    }

    [Fact]
    public async Task AKubeadmMachineThatDidNotComeBack_KeepsItsPlaceInTheLine()
    {
        // Arrange — a machine that was told to restart and was not seen back has not had its
        // turn: the note about the run has to name it among those not restarted.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        machines.On("10.0.0.31").NeverRestarts = true;

        // Act
        BareMetalOutcome outcome = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"), onlyInItsTurn: true);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.NothingWasTried.Should().BeFalse("the machine was given the order");
        (await StillWaiting(clusterId)).Should().Contain("10.0.0.31");
    }

    [Fact]
    public async Task StoppingTheRunOnAKubeadmCluster_LeavesTheMachinesThatWereWaitingAlone()
    {
        // Arrange — one machine done, four to go.
        Guid clusterId = await AClusterOfFive();
        await Rolling().AskAsync(tenantId, clusterId, withoutMovingWork: false, TheDayItWasBuilt);
        await Rolling().RunOnceAsync(TheDayItWasBuilt);

        // Act
        BareMetalOutcome stopped = await Door().StopRestartingAllMachinesAsync(tenantId, clusterId);
        await Rolling().RunOnceAsync(TheDayItWasBuilt.AddMinutes(1));

        // Assert
        stopped.Succeeded.Should().BeTrue(stopped.Message);
        machines.Restarts.Should().Equal("10.0.0.31");
        (await StillWaiting(clusterId)).Should().BeEmpty();
        (await Stored(clusterId)).RestartAllNote.Should().StartWith("Stopped by an operator").And.Contain("Not restarted: 10.0.0.32, 10.0.0.21, 10.0.0.22, 10.0.0.23");
    }

    private sealed class Linux(string address)
    {
        public string Address { get; } = address;

        public string Hostname { get; } = $"node-{address[(address.LastIndexOf('.') + 1)..]}";

        public bool InACluster { get; set; }

        public bool Dead { get; set; }

        /// <summary>The day this machine's certificates run out. A machine is born with a year.</summary>
        public DateTime CertificatesRunOut { get; set; } = PretendLinux.BornWith;

        /// <summary>Does its API server answer right now?</summary>
        public bool ApiAnswers { get; set; } = true;

        /// <summary>Does its API server answer again after its certificates were renewed?</summary>
        public bool ComesBack { get; set; } = true;

        /// <summary>How many times this machine has started. A restart is one more.</summary>
        public int Starts { get; set; } = 1;

        /// <summary>Does it take the order to restart and then stay exactly as it is?</summary>
        public bool NeverRestarts { get; set; }

        /// <summary>How many questions it leaves unanswered after a restart, before it is up again.</summary>
        public int SilentAfterARestartFor { get; set; }

        /// <summary>How many questions it still leaves unanswered right now.</summary>
        public int Silent { get; set; }

        /// <summary>Does its etcd stay down once the machine has restarted?</summary>
        public bool EtcdStaysDownAfterARestart { get; set; }

        /// <summary>Is its etcd down right now, although the machine answers?</summary>
        public bool EtcdDown { get; set; }

        /// <summary>Does Kubernetes call its node ready for work?</summary>
        public bool NodeReady { get; set; } = true;

        /// <summary>How many updates of its operating system wait to be installed.</summary>
        public int PatchesWaiting { get; set; }

        /// <summary>How many of those are security patches.</summary>
        public int SecurityPatchesWaiting { get; set; }

        /// <summary>Has something been installed that only a restart brings into use?</summary>
        public bool WaitsForARestart { get; set; }

        /// <summary>When the machine last asked for new package lists. A fresh machine did so this morning.</summary>
        public DateTime? ListsFrom { get; set; } = new DateTime(2026, 12, 14, 6, 0, 0, DateTimeKind.Utc);

        /// <summary>What the machine answers about its patches instead, when a test wants an answer that was cut short.</summary>
        public string? PatchAnswer { get; set; }

        /// <summary>The Kubernetes release its kubelet is.</summary>
        public string Kubelet { get; set; } = "1.37.3";

        /// <summary>Does it install the new kubelet and go on reporting in with the old one?</summary>
        public bool KubeletNeverReportsIn { get; set; }

        /// <summary>The release its node last reported in with. Normally the kubelet's own.</summary>
        public string NodeReports { get; set; } = "1.37.3";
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

        /// <summary>The day the certificates of a machine that just joined run out.</summary>
        public static readonly DateTime BornWith = new DateTime(2027, 12, 10, 13, 20, 10, DateTimeKind.Utc);

        /// <summary>The day renewed certificates run out.</summary>
        public static readonly DateTime RenewedUntil = new DateTime(2028, 10, 20, 8, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// The administrator's kubeconfig as kubeadm writes it: it carries a certificate, and
        /// that certificate runs out with the machine's others.
        /// </summary>
        public static string KubeconfigUntil(DateTime runsOut)
        {
            using ECDsa key = ECDsa.Create();
            CertificateRequest request = new CertificateRequest("CN=kubernetes-admin", key, HashAlgorithmName.SHA256);
            using X509Certificate2 certificate = request.CreateSelfSigned(runsOut.AddYears(-1), runsOut);
            string inside = Convert.ToBase64String(Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()));

            return $"""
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
                    client-certificate-data: {inside}
                """;
        }

        private static string CertificatesOf(Linux linux)
        {
            long second = new DateTimeOffset(linux.CertificatesRunOut).ToUnixTimeSeconds();
            long authority = new DateTimeOffset(BornWith.AddYears(9)).ToUnixTimeSeconds();
            return $"certificate pki/apiserver.crt {second}\nauthority pki/ca.crt {authority}\ncertificate admin.conf {second}\n";
        }

        private static string Renew(Linux linux)
        {
            bool answered = linux.ApiAnswers;
            linux.CertificatesRunOut = RenewedUntil;
            linux.ApiAnswers = linux.ComesBack;

            return $"was-ready={(answered ? "yes" : "no")}\nrenewed=yes\nready={(linux.ApiAnswers ? "yes" : "no")}\n{CertificatesOf(linux)}";
        }

        private readonly Dictionary<string, Linux> rack = [];
        private readonly List<string> etcd = [];
        private readonly Dictionary<string, string> failing = [];

        public List<(string Address, string Step, string Script, SshMachine Machine)> Asked { get; } = [];

        public List<string> Downloaded { get; } = [];

        /// <summary>The machines that were told to restart, in the order they were told.</summary>
        public List<string> Restarts { get; } = [];

        /// <summary>The release the cluster as a whole has been upgraded to, as kubeadm keeps it.</summary>
        public string ClusterRuns { get; set; } = "1.37.3";

        /// <summary>Each machine whose kubeadm was upgraded, and whether it upgraded the cluster or only itself.</summary>
        public List<(string Address, string What)> KubeadmUpgrades { get; } = [];

        /// <summary>The machines whose kubelet was upgraded, in order.</summary>
        public List<string> KubeletUpgrades { get; } = [];

        public string? Uploaded { get; private set; }

        public bool DownloadsFail { get; set; }

        public IEnumerable<string> EtcdAddresses => etcd;

        public static string FingerprintOf(string address) => $"SHA256:host-key-of-{address}";

        public Linux Fresh(string address) => rack[address] = new Linux(address);

        public void Dies(string address) => rack[address].Dead = true;

        public void FailStep(string step, string error) => failing[step] = error;

        public void Mend(string step) => failing.Remove(step);

        public Linux On(string address) => rack[address];

        private static string MemberIdOf(string address) => Convert.ToHexString(Encoding.ASCII.GetBytes(address[^2..])).ToLowerInvariant();

        /// <summary>Called with the name of each step a machine is asked to take, as it is asked.</summary>
        public Action<string>? OnStep { get; set; }

        public Task<ShellAnswer> RunAsync(SshMachine machine, string script, TimeSpan timeout, CancellationToken ct)
        {
            if (!rack.TryGetValue(machine.Address, out Linux? linux) || linux.Dead)
            {
                return Task.FromResult(ShellAnswer.Unreachable($"Could not reach {machine.Address}:{machine.Port} over SSH: timed out"));
            }

            if (linux.Silent > 0)
            {
                // The machine is on its way down or up after a restart.
                linux.Silent--;
                return Task.FromResult(ShellAnswer.Unreachable($"Could not reach {machine.Address}:{machine.Port} over SSH: connection refused"));
            }

            string shown = FingerprintOf(machine.Address);

            if (!SshFingerprint.Matches(machine.Fingerprint, shown))
            {
                return Task.FromResult(new ShellAnswer(255, "", $"The machine at {machine.Address} did not show the host key EntKube pinned for it.", shown));
            }

            string step = script.StartsWith("# entkube: ", StringComparison.Ordinal) ? script[11..script.IndexOf('\n')] : "none";
            Asked.Add((machine.Address, step, script, machine));
            OnStep?.Invoke(step);

            if (failing.TryGetValue(step, out string? error))
            {
                return Task.FromResult(new ShellAnswer(1, "", error, shown));
            }

            string output = step switch
            {
                "probe" => $"os=ubuntu\nversion=24.04\nhostname={linux.Hostname}\ncpus=2\nmemory=2972\ncgroup=cgroup2fs\nowns-address=yes\nin-a-cluster={(linux.InACluster ? "yes" : "no")}\n",
                "init" => Init(linux),
                "read-identity" => Identity,
                "read-kubeconfig" => KubeconfigUntil(linux.CertificatesRunOut),
                "certificate-dates" => CertificatesOf(linux),
                "renew-certificates" => Renew(linux),
                "join-material" => $"{(script.Contains("upload-certs") ? $"certkey={CertificateKey}\n" : "")}token={Token}\nhash=sha256:{new string('a', 64)}\n",
                "join" => Join(linux, script),
                "etcd-view" => EtcdView(),
                "etcd-remove-member" => RemoveMember(script),
                "rebuild" => Rebuild(linux),
                "reset" => Reset(linux),
                "look-at-start" => $"start=start-{linux.Starts}-of-{linux.Address}\nkubelet=yes\n{(script.Contains("/readyz") ? $"api={(linux.ApiAnswers ? "yes" : "no")}\n" : "")}",
                "restart" => Restart(linux),
                "kubelet-runs" => $"kubelet=v{linux.Kubelet}\n",
                "upgrade-kubeadm" => UpgradeKubeadm(linux, script),
                "upgrade-kubelet" => UpgradeKubelet(linux, script),
                "node-runs" => NodeRuns(script),
                "os-patches" => linux.PatchAnswer ?? OsPatches(linux),
                "node-is-ready" => $"ready={(rack.Values.Single(l => script.Contains($"kubectl get node {l.Hostname} ")).NodeReady ? "True" : "False")}\n",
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
                $"{{\"endpoint\":\"https://{address}:2379\",\"health\":{(rack[address].Dead || rack[address].Silent > 0 || rack[address].EtcdDown ? "false" : "true")},\"took\":\"9ms\"}}");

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

        private static string ReleaseIn(string script, string package) =>
            System.Text.RegularExpressions.Regex.Match(script, package + @"=([0-9.]+)-\*").Groups[1].Value;

        private string UpgradeKubeadm(Linux linux, string script)
        {
            string release = ReleaseIn(script, "kubeadm");
            bool first = script.Contains("kubeadm upgrade apply") && ClusterRuns != release;

            if (first)
            {
                ClusterRuns = release;
            }

            KubeadmUpgrades.Add((linux.Address, first ? "cluster" : "machine"));
            return $"upgraded={(first ? "cluster" : "machine")}\n";
        }

        private string UpgradeKubelet(Linux linux, string script)
        {
            linux.Kubelet = ReleaseIn(script, "kubelet");

            if (!linux.KubeletNeverReportsIn)
            {
                linux.NodeReports = linux.Kubelet;
            }

            KubeletUpgrades.Add(linux.Address);
            return $"kubelet=v{linux.Kubelet}\n";
        }

        private string NodeRuns(string script)
        {
            Linux node = rack.Values.Single(l => script.Contains($"kubectl get node {l.Hostname} "));
            return $"ready={(node.NodeReady ? "True" : "False")}\nkubelet=v{node.NodeReports}\n";
        }

        private static string OsPatches(Linux linux)
        {
            string lists = linux.ListsFrom is null ? "unknown" : new DateTimeOffset(linux.ListsFrom.Value).ToUnixTimeSeconds().ToString();

            return $"waiting={Math.Max(linux.PatchesWaiting, linux.SecurityPatchesWaiting)}\nsecurity={linux.SecurityPatchesWaiting}\n"
                + $"restart={(linux.WaitsForARestart ? "yes" : "no")}\nlists-from={lists}\n";
        }

        private string Restart(Linux linux)
        {
            Restarts.Add(linux.Address);

            if (!linux.NeverRestarts)
            {
                linux.Starts++;
                linux.WaitsForARestart = false;
                linux.Silent = linux.SilentAfterARestartFor;
                linux.EtcdDown = linux.EtcdStaysDownAfterARestart;
            }

            return "ordered=yes\n";
        }
    }
}
