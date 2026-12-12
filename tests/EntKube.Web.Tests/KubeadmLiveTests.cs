using System.Diagnostics;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// A kubeadm cluster built, grown, shrunk, lost and rebuilt on real Linux machines, through the
/// same service the pages use and over real SSH.
///
/// <para>No-op unless <c>ENTKUBE_KUBEADM_TEST_MACHINES</c> lists four machines' IP addresses
/// (comma separated) that run Ubuntu or Debian and belong to no cluster,
/// <c>ENTKUBE_KUBEADM_TEST_KEY</c> names an SSH private key file they accept, and
/// <c>ENTKUBE_KUBEADM_TEST_USER</c> names the user it is for.</para>
///
/// <para>It leaves the machines as it found them: the last step takes the cluster off all four.</para>
/// </summary>
public sealed class KubeadmLiveTests : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static bool Enabled => !string.IsNullOrWhiteSpace(Machines) && !string.IsNullOrWhiteSpace(KeyPath);

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly InMemorySnapshotStore store = new();
    private readonly SshMachineShell shell = new();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_cluster_is_built_grown_shrunk_lost_and_rebuilt_on_real_machines()
    {
        if (!Enabled)
        {
            return;
        }

        string[] addresses = Machines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        addresses.Should().HaveCount(4, "the test needs three control planes and a worker");
        (string first, string second, string third, string worker) = (addresses[0], addresses[1], addresses[2], addresses[3]);
        string sshKey = await File.ReadAllTextAsync(KeyPath!);

        Guid tenantId = Guid.NewGuid(), environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "live" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);

        // The pod network is installed the way EntKube installs it: Cilium from the catalog,
        // through the component lifecycle, with the kubeconfig the kubeadm service put in the vault.

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("kubeadm-live-test");
        KubernetesClientFactory k8s = new(gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ComponentLifecycleService lifecycle = TestServices.BuildLifecycle(testDb, k8s, gate: gate);

        KubeadmClusterService clusters = new KubeadmClusterService(
            testDb.Factory, vault, shell, store,
            (tenant, cluster, ct) => InstallCiliumAsync(lifecycle, tenant, cluster),
            NodeWork.StaysWhereItIs, NodeWork.NothingToReopen, NullLogger<KubeadmClusterService>.Instance);

        // ── Built: one machine becomes a cluster.

        BareMetalOutcome created = await clusters.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-live", $"https://{first}:6443", "1.37.3", ControlPlanes: 3,
            FirstMachineAddress: first, FirstMachineFingerprint: null, RegistryMirrors: [],
            SshUser: User, SshPort: 22, SshPrivateKey: sshKey));

        created.Succeeded.Should().BeTrue(created.Message);
        created.Message.Should().NotContain("pod network could not", "Cilium from the catalog must install on a new kubeadm cluster");
        Guid clusterId = created.ClusterId!.Value;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            stored.SnapshotStorageLinkId = Guid.NewGuid();
            await db.SaveChangesAsync();
        }

        SshMachine firstMachine = await MachineAsync(clusterId, first, sshKey);

        // ── Grown: a worker, then two more control planes. Each control plane is preceded by a snapshot.

        BareMetalOutcome workerJoined = await clusters.AddMachineAsync(tenantId, clusterId, worker, BareMetalMachineRole.Worker, fingerprint: null);
        workerJoined.Succeeded.Should().BeTrue(workerJoined.Message);

        foreach (string address in new[] { second, third })
        {
            BareMetalOutcome joined = await clusters.AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, fingerprint: null);
            joined.Succeeded.Should().BeTrue(joined.Message);
        }

        store.Objects.Should().HaveCount(2, "a copy of etcd is stored before each control plane joins");

        ControlPlaneView three = await clusters.ObserveControlPlaneAsync(tenantId, clusterId);
        three.Members.Select(m => m.Address).Should().BeEquivalentTo([first, second, third]);
        three.Members.Should().OnlyContain(m => m.IsHealthy && !m.IsLearner);

        // Every node ready means the pod network works on all four machines.

        await WaitForAsync("all four nodes to be ready", async () =>
        {
            ShellAnswer nodes = await OnAsync(firstMachine, "kubectl get nodes --no-headers");
            return nodes.Succeeded && nodes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(line => line.Contains(" Ready ")) == 4 ? "ready" : null;
        });

        // An address nothing answers on is refused, and nothing is written down about it.

        BareMetalOutcome impostor = await clusters.AddMachineAsync(tenantId, clusterId, "192.0.2.1", BareMetalMachineRole.Worker, fingerprint: null);
        impostor.Succeeded.Should().BeFalse("nothing answers on that address");

        // ── Shrunk: a healthy control plane leaves; its seat is gone before it is wiped.

        Guid thirdId = await MachineIdAsync(clusterId, third);
        BareMetalOutcome left = await clusters.RemoveMachineAsync(tenantId, clusterId, thirdId);
        left.Succeeded.Should().BeTrue(left.Message);

        ControlPlaneView two = await clusters.ObserveControlPlaneAsync(tenantId, clusterId);
        two.Members.Select(m => m.Address).Should().BeEquivalentTo([first, second]);

        // ── Lost: something is written, a snapshot is taken, something else is written, and
        // then one of the two control planes disappears. One of two cannot agree on anything.

        (await OnAsync(firstMachine, "kubectl create configmap before-snapshot -n default --from-literal=a=1")).Succeeded.Should().BeTrue();
        (await OnAsync(firstMachine, "kubectl create secret generic kept -n default --from-literal=word=hunter2")).Succeeded.Should().BeTrue();

        BareMetalOutcome snapshot = await clusters.TakeSnapshotAsync(tenantId, clusterId);
        snapshot.Succeeded.Should().BeTrue(snapshot.Message);

        (await OnAsync(firstMachine, "kubectl create configmap after-snapshot -n default --from-literal=a=1")).Succeeded.Should().BeTrue();

        SshMachine secondMachine = await MachineAsync(clusterId, second, sshKey);

        // A lost machine does not say goodbye. `kubeadm reset` would give up the machine's etcd
        // seat politely and leave a healthy etcd of one, with nothing to restore; so the
        // containers are simply stopped, as a power cut would stop them.

        const string powerCut = "sudo systemctl stop kubelet\nsudo crictl rm -fa > /dev/null\n";
        (await shell.RunAsync(secondMachine, powerCut, TimeSpan.FromMinutes(5), CancellationToken.None)).Succeeded.Should().BeTrue();

        Guid snapshotId;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            snapshotId = (await db.EtcdSnapshots.OrderByDescending(s => s.TakenAt).FirstAsync()).Id;
        }

        // ── Rebuilt: on the first machine, from the snapshot, as the same cluster.

        BareMetalOutcome rebuilt = await clusters.RestoreAsync(tenantId, clusterId, snapshotId, first, fingerprint: null);
        rebuilt.Succeeded.Should().BeTrue(rebuilt.Message);

        ControlPlaneView one = await clusters.ObserveControlPlaneAsync(tenantId, clusterId);
        one.Members.Should().ContainSingle().Which.Address.Should().Be(first);

        firstMachine = await MachineAsync(clusterId, first, sshKey);

        string configMaps = await WaitForAsync("the rebuilt API server to answer", async () =>
        {
            ShellAnswer listed = await OnAsync(firstMachine, "kubectl get configmaps -n default --no-headers");
            return listed.Succeeded ? listed.Output : null;
        });

        configMaps.Should().Contain("before-snapshot");
        configMaps.Should().NotContain("after-snapshot", "what was written after the snapshot is gone");

        // The Secret was encrypted with the cluster's key. It reads, so the rebuilt control plane has the same key.

        ShellAnswer secret = await OnAsync(firstMachine, "kubectl get secret kept -n default -o jsonpath={.data.word} | base64 -d");
        secret.Output.Trim().Should().Be("hunter2");

        // The worker was never touched, and still knows the cluster: same certificate authorities.

        await WaitForAsync("the worker to be ready again", async () =>
        {
            ShellAnswer nodes = await OnAsync(firstMachine, "kubectl get nodes --no-headers");
            return nodes.Output.Split('\n').Any(line => line.Contains(" Ready ") && !line.Contains("control-plane")) ? "ready" : null;
        });

        // The machine that was lost is no longer the cluster's, so nobody else will clean it:
        // the test wipes what it broke.

        (await shell.RunAsync(secondMachine, KubeadmScripts.Reset(), TimeSpan.FromMinutes(5), CancellationToken.None)).Succeeded.Should().BeTrue();

        // ── Taken down: the cluster comes off every machine that is still listed.

        BareMetalOutcome down = await clusters.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
        down.Succeeded.Should().BeTrue(down.Message);

        foreach (string address in addresses)
        {
            ShellAnswer probe = await shell.RunAsync(
                new SshMachine(address, 22, User, sshKey, Fingerprint: null), KubeadmScripts.Probe(address), TimeSpan.FromMinutes(1), CancellationToken.None);

            // The third machine was wiped when it left, the second by the test's own hand.
            KubeadmScripts.ReadProbe(probe.Output).InACluster.Should().BeFalse($"{address} must be left as it was found");
        }
    }

    private static async Task<string?> InstallCiliumAsync(ComponentLifecycleService lifecycle, Guid tenantId, Guid clusterId)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(CatalogPodNetwork.ComponentKey)!;
        ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
        registration.HelmValues = CatalogComponentRegistrar.MergeFormValues(entry, new Dictionary<string, string>(), []);

        ClusterComponent component = await lifecycle.RegisterComponentAsync(tenantId, clusterId, registration);
        HelmCommand command = await lifecycle.GetInstallCommandAsync(tenantId, component.Id);
        HelmExecutionResult result = await lifecycle.ExecuteHelmAsync(tenantId, component.Id, command);

        return result.Success ? null : result.Output;
    }

    /// <summary>Run one command on a control plane as its administrator.</summary>
    private Task<ShellAnswer> OnAsync(SshMachine machine, string command) =>
        shell.RunAsync(machine, $"export KUBECONFIG=/etc/kubernetes/admin.conf\n{command}\n", TimeSpan.FromMinutes(1), CancellationToken.None);

    private async Task<SshMachine> MachineAsync(Guid clusterId, string address, string sshKey)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        BareMetalMachine machine = await db.BareMetalMachines.SingleAsync(m => m.BareMetalCluster.ClusterId == clusterId && m.Address == address);
        machine.Fingerprint.Should().StartWith("SHA256:", "the host key a machine showed is pinned the first time");

        return new SshMachine(address, 22, User, sshKey, machine.Fingerprint);
    }

    private async Task<Guid> MachineIdAsync(Guid clusterId, string address)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return (await db.BareMetalMachines.SingleAsync(m => m.BareMetalCluster.ClusterId == clusterId && m.Address == address)).Id;
    }

    /// <summary>
    /// Asks until there is an answer. Measured with a Stopwatch: a machine that sleeps mid-run
    /// moves the wall clock, not this.
    /// </summary>
    private static async Task<string> WaitForAsync(string what, Func<Task<string?>> ask)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (waited.Elapsed < Patience)
        {
            string? answer = await ask();

            if (answer is not null)
            {
                return answer;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"Waited {Patience} for {what}.");
    }
}
