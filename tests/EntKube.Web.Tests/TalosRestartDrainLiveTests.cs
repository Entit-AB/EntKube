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
/// Moving the work off a Talos machine before EntKube restarts it, on real machines with the
/// real <c>talosctl</c> and <c>kubectl</c>: is a workload really running elsewhere before the
/// machine goes down, is the node open again afterwards, is a machine left alone when its
/// work may not be moved, and what becomes of the work when the operator says not to move it?
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_DRAIN_TEST_MACHINES</c> lists three addresses of
/// machines that are waiting for a configuration: the first becomes the control plane, the
/// other two workers. They must be able to restart themselves (virtual machines or real ones,
/// not the container rig). <c>ENTKUBE_TALOS_DRAIN_TEST_DISK</c> names the disk Talos installs
/// to (<c>/dev/vda</c> when unset), <c>ENTKUBE_TALOSCTL</c> the binary when it is not on the path.</para>
///
/// <para>The part about a workload that may not be moved waits out <c>kubectl drain</c>'s
/// five minutes, so the whole test takes about a quarter of an hour.</para>
/// </summary>
public sealed class TalosRestartDrainLiveTests(ITestOutputHelper output) : IDisposable
{
    private const string Shop = "shop";

    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_DRAIN_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Disk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_DRAIN_TEST_DISK") ?? "/dev/vda";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_workload_is_running_elsewhere_before_its_machine_restarts_and_one_that_may_not_be_moved_keeps_its_machine_up()
    {
        if (Machines.Length < 3)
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

        // The real way to Kubernetes, the one the application uses: the node service, which
        // finds a machine's node by its address and has kubectl drain it.

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("talos-restart-drain-live-test");
        KubernetesProxyClientPool pool = new(NullLogger<KubernetesProxyClientPool>.Instance);
        KubernetesClientFactory k8s = new(gate, pool);

        NodeManagementService nodes = new NodeManagementService(
            testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new ClusterClientFactory(testDb.Factory, k8s, pool), NullLogger<NodeManagementService>.Instance);

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, new InMemorySnapshotStore(),
            nodes.ForgetNodeAtAsync, nodes.EmptyNodeAtAsync, nodes.ReopenNodeAtAsync,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        // ── A control plane and two workers, installed to their disks.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-drain", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: Disk, FirstMachineAddress: Machines[0], FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        foreach (string address in Machines[1..3])
        {
            BareMetalOutcome joined = await talos.AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.Worker, null);
            joined.Succeeded.Should().BeTrue(joined.Message);
        }

        string kubeconfig = await KubeconfigAsync(vault, clusterId);
        DateTime today = DateTime.UtcNow;
        (await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, today)).Should().Be(3);

        // ── One small workload. It lands on one of the two workers.

        await k8s.ApplyManifestAsync(Workload, kubeconfig);
        (string firstPod, string firstHome) = await WhereTheWorkloadRunsAsync(k8s, kubeconfig);
        Machines[1..3].Should().Contain(firstHome, "the control plane takes no ordinary work");
        output.WriteLine($"the workload runs as {firstPod} on {firstHome}");

        // ── That worker is restarted. The workload must be running on the other worker when
        // EntKube comes back, as another pod: the first one was moved, not left to go down.

        BareMetalMachine before = await MachineAsync(clusterId, firstHome);
        Stopwatch took = Stopwatch.StartNew();
        BareMetalOutcome restarted = await talos.RestartMachineAsync(tenantId, clusterId, before.Id, today);

        output.WriteLine($"{firstHome}: {restarted.Message} [{took.Elapsed:m\\:ss}]");
        restarted.Succeeded.Should().BeTrue(restarted.Message);
        restarted.Message.Should().Contain("moved to other machines first").And.NotContain("still closed");

        (string secondPod, string secondHome) = await WhereTheWorkloadRunsAsync(k8s, kubeconfig);
        output.WriteLine($"afterwards the workload runs as {secondPod} on {secondHome}");
        secondHome.Should().Be(Machines[1..3].Single(a => a != firstHome));
        secondPod.Should().NotBe(firstPod);

        (await MachineAsync(clusterId, firstHome)).KubeletCertificateExpiresAt
            .Should().BeAfter(before.KubeletCertificateExpiresAt!.Value, "the machine really started anew");

        (await IsClosedAsync(k8s, kubeconfig, firstHome)).Should().BeFalse("the node is open to new work again after the restart");

        // ── Now the workload says it may never be interrupted. Its machine is asked to
        // restart: Kubernetes refuses to move the pod, so the machine must stay up, with
        // the same pod on it and its node open again.

        await k8s.ApplyManifestAsync(NeverInterrupt, kubeconfig);
        await Task.Delay(TimeSpan.FromSeconds(10));

        BareMetalMachine guarded = await MachineAsync(clusterId, secondHome);
        took.Restart();
        BareMetalOutcome refused = await talos.RestartMachineAsync(tenantId, clusterId, guarded.Id, today);

        output.WriteLine($"{secondHome}, guarded: {refused.Message} [{took.Elapsed:m\\:ss}]");
        refused.Succeeded.Should().BeFalse();
        refused.Message.Should().Contain("was not restarted").And.Contain("disruption budget").And.Contain("without moving");

        (await WhereTheWorkloadRunsAsync(k8s, kubeconfig)).Should().Be((secondPod, secondHome), "nothing was moved and nothing went down");
        (await IsClosedAsync(k8s, kubeconfig, secondHome)).Should().BeFalse("a node EntKube closed for a restart that did not happen is opened again");

        await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, today.AddDays(2));
        (await MachineAsync(clusterId, secondHome)).KubeletCertificateExpiresAt.Should().Be(guarded.KubeletCertificateExpiresAt, "the machine was not restarted");
        (await StoredAsync(clusterId)).ChangeInProgress.Should().BeNull();

        // ── The operator chooses to restart it anyway, without moving anything. The machine
        // ends the pod as it goes down, whatever the budget says, and Kubernetes starts
        // another one on the other worker afterwards. The ended pod stays listed.

        took.Restart();
        BareMetalOutcome anyway = await talos.RestartMachineAsync(tenantId, clusterId, guarded.Id, today, withoutMovingWork: true);

        output.WriteLine($"{secondHome}, without moving: {anyway.Message} [{took.Elapsed:m\\:ss}]");
        anyway.Succeeded.Should().BeTrue(anyway.Message);
        anyway.Message.Should().NotContain("moved");

        (await MachineAsync(clusterId, secondHome)).KubeletCertificateExpiresAt.Should().BeAfter(guarded.KubeletCertificateExpiresAt!.Value);

        output.WriteLine($"the pods right after: {await PodsAsync(k8s, kubeconfig)}");
        (string thirdPod, string thirdHome) = await WhereTheWorkloadRunsAsync(k8s, kubeconfig);
        output.WriteLine($"in the end the workload runs as {thirdPod} on {thirdHome}; all pods: {await PodsAsync(k8s, kubeconfig)}");
        thirdPod.Should().NotBe(secondPod, "a pod that was ended by its machine going down does not come back; another is started");
    }

    /// <summary>
    /// The workload's one pod and the address of the machine it runs on, once there is
    /// exactly one and it is running. Waits up to three minutes, by a stopwatch.
    /// </summary>
    private static async Task<(string Pod, string Machine)> WhereTheWorkloadRunsAsync(KubernetesClientFactory k8s, string kubeconfig)
    {
        Stopwatch waiting = Stopwatch.StartNew();
        string seen = "";

        while (waiting.Elapsed < TimeSpan.FromMinutes(3))
        {
            try
            {
                seen = await k8s.GetJsonAsync("pods", Shop, kubeconfig, "app=web");
                using JsonDocument pods = JsonDocument.Parse(seen);

                // A pod that has ended for good stays listed for a while; it is not the workload any more.

                List<JsonElement> alive = pods.RootElement.GetProperty("items").EnumerateArray()
                    .Where(p => p.GetProperty("status").GetProperty("phase").GetString() is not ("Failed" or "Succeeded"))
                    .ToList();

                List<JsonElement> running = alive
                    .Where(p => p.GetProperty("status").GetProperty("phase").GetString() == "Running"
                        && !p.GetProperty("metadata").TryGetProperty("deletionTimestamp", out _)
                        && p.GetProperty("status").TryGetProperty("containerStatuses", out JsonElement containers)
                        && containers.EnumerateArray().All(c => c.GetProperty("ready").GetBoolean()))
                    .ToList();

                if (running.Count == 1 && alive.Count == 1)
                {
                    return (running[0].GetProperty("metadata").GetProperty("name").GetString()!,
                        running[0].GetProperty("status").GetProperty("hostIP").GetString()!);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                seen = ex.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        throw new TimeoutException($"The workload did not settle on one running pod. Pods: {await PodsAsync(k8s, kubeconfig)}. Last seen: {seen[..Math.Min(seen.Length, 300)]}");
    }

    /// <summary>Every pod of the workload in a line: its name, how it is, why, and on which machine.</summary>
    private static async Task<string> PodsAsync(KubernetesClientFactory k8s, string kubeconfig)
    {
        try
        {
            using JsonDocument pods = JsonDocument.Parse(await k8s.GetJsonAsync("pods", Shop, kubeconfig, "app=web"));

            return string.Join("; ", pods.RootElement.GetProperty("items").EnumerateArray().Select(p =>
            {
                JsonElement status = p.GetProperty("status");
                string reason = status.TryGetProperty("reason", out JsonElement r) ? $" ({r.GetString()})" : "";
                string host = status.TryGetProperty("hostIP", out JsonElement h) ? h.GetString()! : "nowhere";
                string restarts = status.TryGetProperty("containerStatuses", out JsonElement cs)
                    ? string.Join(",", cs.EnumerateArray().Select(c => $"ready={c.GetProperty("ready").GetBoolean()} restarts={c.GetProperty("restartCount").GetInt32()}"))
                    : "no containers";

                return $"{p.GetProperty("metadata").GetProperty("name").GetString()} {status.GetProperty("phase").GetString()}{reason} on {host} [{restarts}]";
            }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    /// <summary>Is the node on the machine with this address closed to new work?</summary>
    private static async Task<bool> IsClosedAsync(KubernetesClientFactory k8s, string kubeconfig, string address)
    {
        using JsonDocument nodes = JsonDocument.Parse(await k8s.GetJsonAllNamespacesAsync("nodes", kubeconfig));

        JsonElement node = nodes.RootElement.GetProperty("items").EnumerateArray()
            .Single(n => n.GetProperty("status").GetProperty("addresses").EnumerateArray().Any(a => a.GetProperty("address").GetString() == address));

        return node.GetProperty("spec").TryGetProperty("unschedulable", out JsonElement closed) && closed.GetBoolean();
    }

    private async Task<string> KubeconfigAsync(VaultService vault, Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        KubernetesCluster cluster = await db.KubernetesClusters.SingleAsync(c => c.Id == clusterId);
        KubeconfigBundle? bundle = await vault.GetKubeconfigBundleByIdAsync(tenantId, cluster.KubeconfigSecretId!.Value);

        return bundle!.ConfigYaml!;
    }

    private async Task<BareMetalMachine> MachineAsync(Guid clusterId, string address) =>
        (await StoredAsync(clusterId)).Machines.Single(m => m.Address == address);

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }

    private const string Workload = """
        apiVersion: v1
        kind: Namespace
        metadata:
          name: shop
        ---
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: web
          namespace: shop
        spec:
          replicas: 1
          selector:
            matchLabels:
              app: web
          template:
            metadata:
              labels:
                app: web
            spec:
              terminationGracePeriodSeconds: 5
              containers:
                - name: web
                  image: registry.k8s.io/pause:3.10
        """;

    private const string NeverInterrupt = """
        apiVersion: policy/v1
        kind: PodDisruptionBudget
        metadata:
          name: web
          namespace: shop
        spec:
          minAvailable: 1
          selector:
            matchLabels:
              app: web
        """;
}
