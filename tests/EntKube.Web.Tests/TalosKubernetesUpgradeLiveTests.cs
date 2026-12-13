using System.Diagnostics;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Upgrading Kubernetes on a Talos cluster, on real machines with the real <c>talosctl</c>:
/// does Talos say beforehand whether it can take the step, does one order take the whole
/// cluster, and is every node on the new release afterwards?
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_K8S_UPGRADE_TEST_MACHINES</c> lists four addresses
/// of machines that are waiting for a configuration: three become control planes, the fourth
/// a worker. <c>ENTKUBE_K8S_UPGRADE_TEST_FROM</c> and <c>ENTKUBE_K8S_UPGRADE_TEST_TO</c> name
/// the release the cluster is built with and the one it is taken to (1.37.0 and 1.37.1 when
/// unset). <c>ENTKUBE_TALOS_UPGRADE_TEST_DISK</c> names the disk Talos installs to
/// (<c>/dev/vda</c> when unset), <c>ENTKUBE_TALOSCTL</c> the binary when it is not on the path.</para>
///
/// <para>The pass is called by the test, the way the host calls it every fifteen seconds.
/// The timer itself is not part of this.</para>
/// </summary>
public sealed class TalosKubernetesUpgradeLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_K8S_UPGRADE_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Disk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_UPGRADE_TEST_DISK") ?? "/dev/vda";

    private static string From => System.Environment.GetEnvironmentVariable("ENTKUBE_K8S_UPGRADE_TEST_FROM") ?? "1.37.0";

    private static string To => System.Environment.GetEnvironmentVariable("ENTKUBE_K8S_UPGRADE_TEST_TO") ?? "1.37.1";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_Talos_cluster_is_taken_to_a_newer_Kubernetes_by_one_order()
    {
        if (Machines.Length < 4)
        {
            return;
        }

        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("talos-kubernetes-upgrade-live-test");
        KubernetesProxyClientPool pool = new(NullLogger<KubernetesProxyClientPool>.Instance);
        KubernetesClientFactory k8s = new(gate, pool);

        NodeManagementService nodes = new NodeManagementService(
            testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new ClusterClientFactory(testDb.Factory, k8s, pool), NullLogger<NodeManagementService>.Instance);

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, new InMemorySnapshotStore(),
            nodes.ForgetNodeAtAsync, nodes.EmptyNodeAtAsync, nodes.ReopenNodeAtAsync,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        // The line is worked through by the same class for both kinds of cluster. This rig has
        // no kubeadm cluster, so the kubeadm service behind it is never asked for anything.

        KubeadmClusterService noKubeadm = new KubeadmClusterService(
            testDb.Factory, vault, new SilentMachines(), new InMemorySnapshotStore(),
            (_, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<KubeadmClusterService>.Instance);

        KubernetesUpgrade upgrading = new KubernetesUpgrade(testDb.Factory, talos, noKubeadm, NullLogger<KubernetesUpgrade>.Instance);

        // ── Three control planes and a worker, with the older Kubernetes.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-k8s-upgrade", $"https://{Machines[0]}:6443", From, ControlPlanes: 3,
            InstallDisk: Disk, FirstMachineAddress: Machines[0], FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        foreach (string address in Machines[1..3])
        {
            BareMetalOutcome joined = await talos.AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null, withoutSnapshot: true);
            joined.Succeeded.Should().BeTrue(joined.Message);
        }

        BareMetalOutcome worker = await talos.AddMachineAsync(tenantId, clusterId, Machines[3], BareMetalMachineRole.Worker, null);
        worker.Succeeded.Should().BeTrue(worker.Message);

        string kubeconfig = await KubeconfigAsync(vault, clusterId);
        Dictionary<string, string> before = await KubeletsAsync(k8s, kubeconfig);
        output.WriteLine($"built: {string.Join(", ", before.Select(n => $"{n.Key} {n.Value}"))}");
        before.Should().HaveCount(4).And.OnlyContain(n => n.Value == From);

        // ── A release Kubernetes cannot go to from here is refused before Talos is asked;
        // one Talos does not know is refused by Talos, and nothing begins.

        BareMetalOutcome back = await upgrading.AskAsync(tenantId, clusterId, "1.36.0", withoutMovingWork: false, DateTime.UtcNow);
        output.WriteLine($"asked for 1.36.0: {back.Message}");
        back.Succeeded.Should().BeFalse();

        BareMetalOutcome unknown = await upgrading.AskAsync(tenantId, clusterId, "1.37.99", withoutMovingWork: false, DateTime.UtcNow);
        output.WriteLine($"asked for 1.37.99: {unknown.Message}");
        unknown.Succeeded.Should().BeFalse();
        (await StoredAsync(clusterId)).KubernetesUpgradeStartedAt.Should().BeNull();

        // ── The upgrade. Asking has Talos look; one pass then does all of it.

        Stopwatch took = Stopwatch.StartNew();
        BareMetalOutcome asked = await upgrading.AskAsync(tenantId, clusterId, To, withoutMovingWork: false, DateTime.UtcNow);
        output.WriteLine($"asked [{took.Elapsed:m\\:ss}]: {asked.Message}");
        asked.Succeeded.Should().BeTrue(asked.Message);
        (await KubeletsAsync(k8s, kubeconfig)).Should().OnlyContain(n => n.Value == From, "asking only looks");

        took.Restart();
        await upgrading.RunOnceAsync(DateTime.UtcNow);

        BareMetalCluster after = await StoredAsync(clusterId);
        output.WriteLine($"upgrade [{took.Elapsed:m\\:ss}]: {after.KubernetesUpgradeNote}");
        after.KubernetesUpgradeNote.Should().StartWith($"The cluster runs Kubernetes {To} now");
        after.KubernetesUpgradeStartedAt.Should().BeNull();
        after.KubernetesVersion.Should().Be(To);
        after.ChangeInProgress.Should().BeNull();

        Dictionary<string, string> now = await KubeletsAsync(k8s, kubeconfig);
        output.WriteLine($"now: {string.Join(", ", now.Select(n => $"{n.Key} {n.Value}"))}");
        now.Should().HaveCount(4).And.OnlyContain(n => n.Value == To);

        ControlPlaneView whole = await talos.ObserveControlPlaneAsync(tenantId, clusterId);
        whole.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);

        // ── Asked again, there is nothing to do.

        BareMetalOutcome again = await upgrading.AskAsync(tenantId, clusterId, To, withoutMovingWork: false, DateTime.UtcNow);
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain($"already runs Kubernetes {To}");
    }

    /// <summary>The kubelet each node has reported in with, by node name, as the cluster's API says.</summary>
    private static async Task<Dictionary<string, string>> KubeletsAsync(KubernetesClientFactory k8s, string kubeconfig)
    {
        using CancellationTokenSource patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using JsonDocument nodes = JsonDocument.Parse(await k8s.GetJsonAsync("nodes", "default", kubeconfig, ct: patience.Token));

        return nodes.RootElement.GetProperty("items").EnumerateArray().ToDictionary(
            node => node.GetProperty("metadata").GetProperty("name").GetString() ?? "",
            node => (node.GetProperty("status").GetProperty("nodeInfo").GetProperty("kubeletVersion").GetString() ?? "").TrimStart('v'));
    }

    /// <summary>The administrator's kubeconfig as it is in the vault right now.</summary>
    private async Task<string> KubeconfigAsync(VaultService vault, Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        KubernetesCluster cluster = await db.KubernetesClusters.SingleAsync(c => c.Id == clusterId);
        KubeconfigBundle? bundle = await vault.GetKubeconfigBundleByIdAsync(tenantId, cluster.KubeconfigSecretId!.Value);

        return bundle!.ConfigYaml!;
    }

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }
}
