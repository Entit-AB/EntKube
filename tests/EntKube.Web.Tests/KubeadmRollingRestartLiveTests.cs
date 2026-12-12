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
/// All machines of a kubeadm cluster restarted with one request, one at a time, on real
/// machines that really go down and come up again, with the application's own way to
/// Kubernetes for moving the work. The test calls the background task's pass itself, again
/// and again, the way the timer does.
///
/// <para>A no-op unless these are set:</para>
/// <list type="bullet">
/// <item><c>ENTKUBE_RESTART_ALL_TEST_ADDRESS</c>: a free address on the machines' own network,
/// reachable from where this test runs. The control planes share it for the API, so the
/// cluster still answers while one of them is down;</item>
/// <item>four machines, given as <c>ENTKUBE_KUBEADM_TEST_MACHINES</c>, <c>ENTKUBE_KUBEADM_TEST_KEY</c>
/// and <c>ENTKUBE_KUBEADM_TEST_USER</c>, the way <see cref="KubeadmLiveTests"/> is given them.</item>
/// </list>
/// </summary>
public sealed class KubeadmRollingRestartLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string? SharedAddress => System.Environment.GetEnvironmentVariable("ENTKUBE_RESTART_ALL_TEST_ADDRESS");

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
    public async Task All_machines_of_a_kubeadm_cluster_are_restarted_one_at_a_time_and_a_run_stops_where_it_must()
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
        unattended = gate.DeclareUnattended("kubeadm-rolling-restart-live-test");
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

        // The line is worked through by the same class for both kinds of cluster. This rig has
        // no Talos cluster, so the Talos service behind it is never asked for anything.

        TalosClusterService noTalos = new TalosClusterService(
            testDb.Factory, vault, (_, _, _) => Task.FromResult(new TalosCommandResult(1, "", "not a Talos machine")), store,
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

        RollingRestart rolling = new RollingRestart(testDb.Factory, noTalos, kubeadm, NullLogger<RollingRestart>.Instance);

        // ── Three control planes that share the API address, and a worker.

        Stopwatch building = Stopwatch.StartNew();

        BareMetalOutcome created = await kubeadm.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-restart-all", $"https://{shared}:6443", "1.37.3", ControlPlanes: 3,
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
            string[] expectedOrder = [worker, .. controlPlanes.Order(StringComparer.Ordinal)];

            // ── All four, with the work moved first. All the while somebody keeps asking the
            // cluster's one address for its nodes.

            Dictionary<string, string> startsBefore = await StartsAsync(addresses);
            Stopwatch took = Stopwatch.StartNew();

            BareMetalOutcome asked = await rolling.AskAsync(tenantId, clusterId, withoutMovingWork: false, DateTime.UtcNow);
            asked.Succeeded.Should().BeTrue(asked.Message);
            (await StartsAsync(addresses)).Should().Equal(startsBefore, "asking only puts the machines in line");

            (int Asked, int Unanswered, TimeSpan LongestSilence) heard;
            List<string> order;

            using (CancellationTokenSource watching = new CancellationTokenSource())
            {
                Task<(int Asked, int Unanswered, TimeSpan LongestSilence)> watch = WatchTheApiAsync(k8s, kubeconfig, watching.Token);
                order = await RunUntilOverAsync(rolling, clusterId, addresses);
                await watching.CancelAsync();
                heard = await watch;
            }

            BareMetalCluster after = await StoredAsync(clusterId);
            output.WriteLine($"first run [{took.Elapsed:m\\:ss}]: {after.RestartAllNote}");
            output.WriteLine($"  order: {string.Join(", ", order)}");
            output.WriteLine($"  the cluster's address meanwhile: asked {heard.Asked} times, {heard.Unanswered} unanswered, longest silence {heard.LongestSilence.TotalSeconds:F0} s");

            after.RestartAllNote.Should().StartWith("Every machine was restarted");
            after.Machines.Should().OnlyContain(m => m.RestartQueuedAt == null);
            after.ChangeInProgress.Should().BeNull();
            order.Should().Equal(expectedOrder, "workers go first, then control planes, each by address, and each pass takes one machine");

            Dictionary<string, string> startsAfter = await StartsAsync(addresses);

            foreach (string address in addresses)
            {
                startsAfter[address].Should().NotBe(startsBefore[address], $"{address} really went down and came up");
            }

            ControlPlaneView whole = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);
            whole.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);

            IReadOnlyList<(string Name, bool Ready, bool Closed)> seen = await NodesAsync(k8s, kubeconfig) ?? [];
            seen.Should().HaveCount(4);
            seen.Should().OnlyContain(n => n.Ready, "the run said every machine was back");
            seen.Should().OnlyContain(n => !n.Closed, "every node that was closed for its restart is open again");

            // ── The last control plane in line loses its etcd while the machine itself stays
            // up. A second run restarts the worker and must stop at the first control plane:
            // of the two that still agree, neither can be spared.

            string last = expectedOrder[^1];

            ShellAnswer broken = await OnAsync(last, """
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

            limping.Members.Count(m => !m.IsHealthy).Should().Be(1, "one control plane's etcd was stopped");

            Dictionary<string, string> startsBeforeSecond = await StartsAsync(addresses);
            took.Restart();

            (await rolling.AskAsync(tenantId, clusterId, withoutMovingWork: true, DateTime.UtcNow)).Succeeded.Should().BeTrue();
            List<string> secondOrder = await RunUntilOverAsync(rolling, clusterId, addresses);

            BareMetalCluster stopped = await StoredAsync(clusterId);
            output.WriteLine($"second run [{took.Elapsed:m\\:ss}]: {stopped.RestartAllNote}");

            secondOrder.Should().Equal(worker);
            stopped.RestartAllNote.Should().StartWith($"Stopped at {expectedOrder[1]}").And.Contain("1 of 3");
            stopped.RestartAllNote.Should().Contain($"Not restarted: {expectedOrder[1]}, {expectedOrder[2]}, {expectedOrder[3]}.");
            stopped.Machines.Should().OnlyContain(m => m.RestartQueuedAt == null, "a run that is over leaves nobody in line");
            stopped.ChangeInProgress.Should().BeNull();

            Dictionary<string, string> startsAfterSecond = await StartsAsync(addresses);

            foreach (string address in controlPlanes)
            {
                startsAfterSecond[address].Should().Be(startsBeforeSecond[address], $"{address} was not restarted");
            }

            // ── The machine that is down is mended by its own button, as an operator would,
            // so that the rig is whole when the cluster is taken down.

            Guid lastId = stopped.Machines.Single(m => m.Address == last).Id;
            BareMetalOutcome mended = await kubeadm.RestartMachineAsync(tenantId, clusterId, lastId, withoutMovingWork: true);
            output.WriteLine($"the control plane whose etcd was down, by its own button: {mended.Message}");
            mended.Succeeded.Should().BeTrue(mended.Message);
        }
        finally
        {
            BareMetalOutcome down = await kubeadm.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
            down.Succeeded.Should().BeTrue(down.Message);
        }
    }

    /// <summary>
    /// Run pass after pass, as the host does, until the cluster says no restart of all
    /// machines is running any more. After each pass the machines are asked which start
    /// they are on: the one that changed is the one that pass restarted, and the list of
    /// those is the order the run really took. Gives up after forty minutes, by a stopwatch.
    /// </summary>
    private async Task<List<string>> RunUntilOverAsync(RollingRestart rolling, Guid clusterId, string[] addresses)
    {
        Stopwatch running = Stopwatch.StartNew();
        Dictionary<string, string> starts = await StartsAsync(addresses);
        List<string> order = [];

        while ((await StoredAsync(clusterId)).RestartAllStartedAt is not null)
        {
            running.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(40), "a restart of four machines does not take this long");
            await rolling.RunOnceAsync(DateTime.UtcNow);

            Dictionary<string, string> now = await StartsAsync(addresses);
            List<string> restarted = addresses.Where(a => now[a] != starts[a]).ToList();
            restarted.Count.Should().BeLessThanOrEqualTo(1, "a pass takes one machine and waits for it");
            order.AddRange(restarted);
            starts = now;

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        return order;
    }

    private async Task<Dictionary<string, string>> StartsAsync(string[] addresses)
    {
        Dictionary<string, string> starts = [];

        foreach (string address in addresses)
        {
            starts[address] = await StartOfAsync(address);
        }

        return starts;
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
