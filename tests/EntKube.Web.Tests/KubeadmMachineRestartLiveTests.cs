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
/// Machines of a kubeadm cluster restarted from EntKube, on real machines that really go
/// down and come up again, with the application's own way to Kubernetes for moving the work.
///
/// <para>A no-op unless these are set:</para>
/// <list type="bullet">
/// <item><c>ENTKUBE_RESTART_TEST_ADDRESS</c>: a free address on the machines' own network,
/// reachable from where this test runs. The control planes share it for the API, so the
/// cluster still answers while one of them is down;</item>
/// <item>four machines, given as <c>ENTKUBE_KUBEADM_TEST_MACHINES</c>, <c>ENTKUBE_KUBEADM_TEST_KEY</c>
/// and <c>ENTKUBE_KUBEADM_TEST_USER</c>, the way <see cref="KubeadmLiveTests"/> is given them.</item>
/// </list>
/// </summary>
public sealed class KubeadmMachineRestartLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string? SharedAddress => System.Environment.GetEnvironmentVariable("ENTKUBE_RESTART_TEST_ADDRESS");

    private static bool Enabled =>
        !string.IsNullOrWhiteSpace(SharedAddress) && !string.IsNullOrWhiteSpace(Machines) && !string.IsNullOrWhiteSpace(KeyPath);

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly InMemorySnapshotStore store = new();
    private readonly SshMachineShell shell = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;
    private string sshKey = "";

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task Machines_of_a_kubeadm_cluster_are_restarted_one_by_one_and_the_cluster_goes_on_working()
    {
        if (!Enabled)
        {
            return;
        }

        string[] addresses = Machines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        addresses.Should().HaveCount(4, "the test needs three control planes and a worker");
        string[] controlPlanes = addresses[..3];
        string worker = addresses[3];
        string shared = SharedAddress!;
        sshKey = await File.ReadAllTextAsync(KeyPath!);

        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "live" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("kubeadm-machine-restart-live-test");
        KubernetesProxyClientPool pool = new(NullLogger<KubernetesProxyClientPool>.Instance);
        KubernetesClientFactory k8s = new(gate, pool);
        ComponentLifecycleService lifecycle = TestServices.BuildLifecycle(testDb, k8s, gate: gate);

        // The work is moved the way the application moves it: the node service and kubectl.

        NodeManagementService nodes = new NodeManagementService(
            testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new ClusterClientFactory(testDb.Factory, k8s, pool), NullLogger<NodeManagementService>.Instance);

        KubeadmClusterService kubeadm = new KubeadmClusterService(
            testDb.Factory, vault, shell, store,
            (tenant, cluster, ct) => InstallPodNetworkAsync(lifecycle, tenant, cluster),
            nodes.EmptyNodeAtAsync, nodes.ReopenNodeAtAsync, NullLogger<KubeadmClusterService>.Instance);

        // ── Three control planes that share the API address, and a worker.

        Stopwatch building = Stopwatch.StartNew();

        BareMetalOutcome created = await kubeadm.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-restart", $"https://{shared}:6443", "1.37.3", ControlPlanes: 3,
            FirstMachineAddress: addresses[0], FirstMachineFingerprint: null, RegistryMirrors: [],
            SshUser: User, SshPort: 22, SshPrivateKey: sshKey,
            SharedApiAddress: true));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        try
        {
            foreach (string address in controlPlanes[1..])
            {
                BareMetalOutcome joined = await kubeadm.AddMachineAsync(
                    tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, fingerprint: null, withoutSnapshot: true);

                joined.Succeeded.Should().BeTrue(joined.Message);
            }

            BareMetalOutcome joinedWorker = await kubeadm.AddMachineAsync(tenantId, clusterId, worker, BareMetalMachineRole.Worker, fingerprint: null);
            joinedWorker.Succeeded.Should().BeTrue(joinedWorker.Message);
            output.WriteLine($"three control planes and a worker after {building.Elapsed:m\\:ss}");

            string kubeconfig = await KubeconfigAsync(vault, clusterId);
            Dictionary<string, Guid> ids = (await StoredAsync(clusterId)).Machines.ToDictionary(m => m.Address, m => m.Id);

            // ── The worker, with its work moved first.

            await RestartAndLookAsync(kubeadm, k8s, kubeconfig, clusterId, ids, worker, "the worker", moveWork: true);

            // ── A control plane, and then the one the cluster was made on. All the while
            // somebody keeps asking the cluster's one address for its nodes.

            foreach (string address in new[] { controlPlanes[1], controlPlanes[0] })
            {
                using CancellationTokenSource watching = new CancellationTokenSource();
                Task<(int Asked, int Unanswered, TimeSpan LongestSilence)> watch = WatchTheApiAsync(k8s, kubeconfig, watching.Token);

                await RestartAndLookAsync(kubeadm, k8s, kubeconfig, clusterId, ids, address, $"control plane {address}", moveWork: true);

                await watching.CancelAsync();
                (int asked, int unanswered, TimeSpan longestSilence) = await watch;
                output.WriteLine($"  the cluster's address meanwhile: asked {asked} times, {unanswered} unanswered, longest silence {longestSilence.TotalSeconds:F0} s");

                ControlPlaneView whole = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);
                whole.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner, "EntKube came back only when etcd was whole again");
            }

            // ── The third control plane loses its etcd while the machine itself stays up.
            // Now two are left to agree, and neither of them may be restarted.

            ShellAnswer broken = await OnAsync(controlPlanes[2], """
                systemctl stop kubelet
                for id in $(crictl ps --name '^etcd$' -q); do crictl stop "$id" > /dev/null; done
                """);

            broken.Succeeded.Should().BeTrue(broken.Said);

            Stopwatch waiting = Stopwatch.StartNew();
            ControlPlaneView limping = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);

            while (limping.Members.Count(m => !m.IsHealthy) != 1 && waiting.Elapsed < TimeSpan.FromMinutes(2))
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                limping = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);
            }

            limping.Members.Count(m => !m.IsHealthy).Should().Be(1, "the third control plane's etcd was stopped");

            string startOfSecond = await StartOfAsync(controlPlanes[1]);
            BareMetalOutcome refused = await kubeadm.RestartMachineAsync(tenantId, clusterId, ids[controlPlanes[1]]);
            output.WriteLine($"with one control plane down, the second: {refused.Message}");
            refused.Succeeded.Should().BeFalse();
            refused.Message.Should().Contain("1 of 3");
            (await StartOfAsync(controlPlanes[1])).Should().Be(startOfSecond, "a refused restart touches nothing");

            // ── The one that is down may be restarted, and the restart is its repair: the
            // machine starts its kubelet, and the kubelet starts etcd. Its kubelet is
            // stopped, so nothing can be moved off it in an orderly way; the operator's
            // choice for such a machine is to restart it without moving anything.

            await RestartAndLookAsync(kubeadm, k8s, kubeconfig, clusterId, ids, controlPlanes[2], "the control plane whose etcd was down", moveWork: false);

            ControlPlaneView mended = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);
            mended.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);
            (await StoredAsync(clusterId)).ChangeInProgress.Should().BeNull();
        }
        finally
        {
            BareMetalOutcome down = await kubeadm.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
            down.Succeeded.Should().BeTrue(down.Message);
        }
    }

    /// <summary>
    /// Restart one machine from EntKube and look at what is true afterwards: it is another
    /// start than before, its node is ready, and its node is open to new work.
    /// </summary>
    private async Task RestartAndLookAsync(
        KubeadmClusterService kubeadm, KubernetesClientFactory k8s, string kubeconfig, Guid clusterId,
        Dictionary<string, Guid> ids, string address, string called, bool moveWork)
    {
        string startBefore = await StartOfAsync(address);
        Stopwatch took = Stopwatch.StartNew();

        BareMetalOutcome outcome = await kubeadm.RestartMachineAsync(tenantId, clusterId, ids[address], withoutMovingWork: !moveWork);

        output.WriteLine($"{called} [{took.Elapsed:m\\:ss}]: {outcome.Message}");
        outcome.Succeeded.Should().BeTrue(outcome.Message);

        if (moveWork)
        {
            outcome.Message.Should().Contain("moved to other machines first");
        }

        outcome.Message.Should().NotContain("still closed");
        (await StartOfAsync(address)).Should().NotBe(startBefore, $"{address} really went down and came up");

        IReadOnlyList<(string Name, bool Ready, bool Closed)> nodes = await NodesAsync(k8s, kubeconfig) ?? [];
        nodes.Should().HaveCount(4);
        nodes.Should().OnlyContain(n => n.Ready, "EntKube said the machine was back");
        nodes.Should().OnlyContain(n => !n.Closed, "the node that was closed for the restart is open again");
    }

    // ──────── Looking at the machines ────────

    /// <summary>Which start of the machine this is. Another value means it went down and came up.</summary>
    private async Task<string> StartOfAsync(string address)
    {
        ShellAnswer answer = await OnAsync(address, "cat /proc/sys/kernel/random/boot_id");
        answer.Succeeded.Should().BeTrue(answer.Said);

        return answer.Output.Trim();
    }

    private Task<ShellAnswer> OnAsync(string address, string script) =>
        shell.RunAsync(new SshMachine(address, 22, User, sshKey, null), script, TimeSpan.FromSeconds(60), CancellationToken.None);

    /// <summary>
    /// Ask the cluster's address for its nodes once a second until told to stop, and keep
    /// count: how often, how often in vain, and the longest stretch without an answer.
    /// Measured with a Stopwatch: a computer that sleeps mid-run moves the wall clock, not this.
    /// </summary>
    private static async Task<(int Asked, int Unanswered, TimeSpan LongestSilence)> WatchTheApiAsync(
        KubernetesClientFactory k8s, string kubeconfig, CancellationToken stop)
    {
        int asked = 0;
        int unanswered = 0;
        TimeSpan longest = TimeSpan.Zero;
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan lastAnswer = clock.Elapsed;

        while (!stop.IsCancellationRequested)
        {
            asked++;

            if (await NodesAsync(k8s, kubeconfig, TimeSpan.FromSeconds(3)) is not null)
            {
                lastAnswer = clock.Elapsed;
            }
            else
            {
                unanswered++;
                TimeSpan silence = clock.Elapsed - lastAnswer;
                longest = silence > longest ? silence : longest;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        }

        return (asked, unanswered, longest);
    }

    /// <summary>
    /// The cluster's nodes as its API lists them: is each ready, and is it closed to new
    /// work. Null when the API does not answer.
    /// </summary>
    private static async Task<IReadOnlyList<(string Name, bool Ready, bool Closed)>?> NodesAsync(
        KubernetesClientFactory k8s, string kubeconfig, TimeSpan? within = null)
    {
        try
        {
            using CancellationTokenSource patience = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(15));
            using JsonDocument nodes = JsonDocument.Parse(await k8s.GetJsonAsync("nodes", "default", kubeconfig, ct: patience.Token));

            if (!nodes.RootElement.TryGetProperty("items", out JsonElement items))
            {
                return null;
            }

            List<(string Name, bool Ready, bool Closed)> seen = [];

            foreach (JsonElement node in items.EnumerateArray())
            {
                string name = node.GetProperty("metadata").GetProperty("name").GetString() ?? "";

                bool ready = node.GetProperty("status").GetProperty("conditions").EnumerateArray()
                    .Any(c => c.GetProperty("type").GetString() == "Ready" && c.GetProperty("status").GetString() == "True");

                bool closed = node.GetProperty("spec").TryGetProperty("unschedulable", out JsonElement unschedulable)
                    && unschedulable.ValueKind == JsonValueKind.True;

                seen.Add((name, ready, closed));
            }

            return seen;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }

    /// <summary>The administrator's kubeconfig as it is in the vault right now.</summary>
    private async Task<string> KubeconfigAsync(VaultService vault, Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        KubernetesCluster cluster = await db.KubernetesClusters.SingleAsync(c => c.Id == clusterId);
        KubeconfigBundle? bundle = await vault.GetKubeconfigBundleByIdAsync(tenantId, cluster.KubeconfigSecretId!.Value);

        return bundle!.ConfigYaml!;
    }

    /// <summary>Installs the catalog's pod network the way the application does for a new kubeadm cluster.</summary>
    private static async Task<string?> InstallPodNetworkAsync(ComponentLifecycleService lifecycle, Guid tenantId, Guid clusterId)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(CatalogPodNetwork.ComponentKey)!;
        ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
        registration.HelmValues = CatalogComponentRegistrar.MergeFormValues(entry, new Dictionary<string, string>(), []);

        ClusterComponent component = await lifecycle.RegisterComponentAsync(tenantId, clusterId, registration);
        HelmCommand command = await lifecycle.GetInstallCommandAsync(tenantId, component.Id);
        HelmExecutionResult result = await lifecycle.ExecuteHelmAsync(tenantId, component.Id, command);

        return result.Success ? null : result.Output;
    }
}
