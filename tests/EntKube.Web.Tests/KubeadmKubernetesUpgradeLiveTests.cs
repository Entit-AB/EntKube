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
/// Upgrading Kubernetes on a kubeadm cluster, on real machines over real SSH: are the
/// machines taken one at a time, control planes first, does only the first of them upgrade
/// the cluster as a whole, is every node back on the new release and open for work, and
/// does the cluster's address keep answering meanwhile?
///
/// <para>A no-op unless <c>ENTKUBE_K8S_UPGRADE_TEST_ADDRESS</c> names a free address the
/// control planes can share, <c>ENTKUBE_KUBEADM_TEST_MACHINES</c> lists four machines (three
/// control planes and a worker) and <c>ENTKUBE_KUBEADM_TEST_KEY</c> names the SSH key.
/// <c>ENTKUBE_K8S_UPGRADE_TEST_FROM</c> and <c>ENTKUBE_K8S_UPGRADE_TEST_TO</c> name the
/// release the cluster is built with and the one it is taken to (1.37.2 and 1.37.3 when
/// unset).</para>
///
/// <para>The passes are called by the test, one after the other, the way the host calls them
/// every fifteen seconds. The timer itself is not part of this.</para>
/// </summary>
public sealed class KubeadmKubernetesUpgradeLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string? SharedAddress => System.Environment.GetEnvironmentVariable("ENTKUBE_K8S_UPGRADE_TEST_ADDRESS");
    private static string From => System.Environment.GetEnvironmentVariable("ENTKUBE_K8S_UPGRADE_TEST_FROM") ?? "1.37.2";
    private static string To => System.Environment.GetEnvironmentVariable("ENTKUBE_K8S_UPGRADE_TEST_TO") ?? "1.37.3";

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
    public async Task A_kubeadm_cluster_is_taken_to_a_newer_Kubernetes_one_machine_at_a_time_control_planes_first()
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
        unattended = gate.DeclareUnattended("kubeadm-kubernetes-upgrade-live-test");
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

        // The upgrade is worked through by the same class for both kinds of cluster. This rig
        // has no Talos cluster, so the Talos service behind it is never asked for anything.

        TalosClusterService noTalos = new TalosClusterService(
            testDb.Factory, vault, (_, _, _) => Task.FromResult(new TalosCommandResult(1, "", "not a Talos machine")), store,
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Immediate);

        KubernetesUpgrade upgrading = new KubernetesUpgrade(testDb.Factory, noTalos, kubeadm, NullLogger<KubernetesUpgrade>.Instance);

        // ── Three control planes that share the API address, and a worker, on the older release.

        Stopwatch building = Stopwatch.StartNew();

        BareMetalOutcome created = await kubeadm.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-k8s-upgrade", $"https://{shared}:6443", From, ControlPlanes: 3,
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
            output.WriteLine($"three control planes and a worker on Kubernetes {From} after {building.Elapsed:m\\:ss}");

            string kubeconfig = await KubeconfigAsync(vault, clusterId);
            string[] expectedOrder = [.. controlPlanes.Order(StringComparer.Ordinal), worker];

            (await KubeletsAsync(addresses)).Values.Should().OnlyContain(v => v == From);
            Dictionary<string, string> startsBefore = await StartsAsync(addresses);

            // ── A release that is older is refused, and nothing begins.

            BareMetalOutcome back = await upgrading.AskAsync(tenantId, clusterId, "1.36.0", withoutMovingWork: false, DateTime.UtcNow);
            output.WriteLine($"asked for 1.36.0: {back.Message}");
            back.Succeeded.Should().BeFalse();

            // ── The upgrade, with the work moved first. All the while somebody keeps asking
            // the cluster's one address for its nodes.

            Stopwatch took = Stopwatch.StartNew();

            BareMetalOutcome asked = await upgrading.AskAsync(tenantId, clusterId, To, withoutMovingWork: false, DateTime.UtcNow);
            output.WriteLine(asked.Message);
            asked.Succeeded.Should().BeTrue(asked.Message);
            (await KubeletsAsync(addresses)).Values.Should().OnlyContain(v => v == From, "asking only writes the request down");

            (int Asked, int Unanswered, TimeSpan LongestSilence) heard;
            List<string> order;

            using (CancellationTokenSource watching = new CancellationTokenSource())
            {
                Task<(int Asked, int Unanswered, TimeSpan LongestSilence)> watch = WatchTheApiAsync(k8s, kubeconfig, watching.Token);
                order = await RunUntilOverAsync(upgrading, clusterId, addresses);
                await watching.CancelAsync();
                heard = await watch;
            }

            BareMetalCluster after = await StoredAsync(clusterId);
            output.WriteLine($"upgrade [{took.Elapsed:m\\:ss}]: {after.KubernetesUpgradeNote}");
            output.WriteLine($"  order: {string.Join(", ", order)}");
            output.WriteLine($"  the cluster's address meanwhile: asked {heard.Asked} times, {heard.Unanswered} unanswered, longest silence {heard.LongestSilence.TotalSeconds:F0} s");

            after.KubernetesUpgradeNote.Should().StartWith($"The cluster runs Kubernetes {To} now");
            after.KubernetesVersion.Should().Be(To);
            after.ChangeInProgress.Should().BeNull();
            order.Should().Equal(expectedOrder, "control planes go first, each by address, then workers, and each pass takes one machine");

            (await KubeletsAsync(addresses)).Values.Should().OnlyContain(v => v == To);
            (await StartsAsync(addresses)).Should().Equal(startsBefore, "no machine is restarted for this");

            // What runs the cluster is the new release on every control plane, and the cluster's
            // own record of itself says the same.

            foreach (string address in controlPlanes)
            {
                ShellAnswer images = await OnAsync(address, "sudo grep -h 'image:' /etc/kubernetes/manifests/kube-apiserver.yaml /etc/kubernetes/manifests/kube-controller-manager.yaml /etc/kubernetes/manifests/kube-scheduler.yaml");
                images.Succeeded.Should().BeTrue(images.Said);
                images.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(3).And.OnlyContain(line => line.Trim().EndsWith($":v{To}"), $"{address} runs the new control plane");
            }

            ControlPlaneView whole = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);
            whole.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);

            IReadOnlyList<(string Name, bool Ready, bool Closed)> seen = await NodesAsync(k8s, kubeconfig) ?? [];
            seen.Should().HaveCount(4);
            seen.Should().OnlyContain(n => n.Ready, "the run said every machine was back");
            seen.Should().OnlyContain(n => !n.Closed, "every node that was closed for its upgrade is open again");

            // ── Asked again, there is nothing to do.

            BareMetalOutcome again = await upgrading.AskAsync(tenantId, clusterId, To, withoutMovingWork: false, DateTime.UtcNow);
            output.WriteLine($"asked again: {again.Message}");
            again.Succeeded.Should().BeFalse();
            again.Message.Should().Contain($"already runs Kubernetes {To}");

            // ── A machine added now is prepared with the new release. The worker is taken
            // out and added again to see it.

            Guid workerId = after.Machines.Single(m => m.Address == worker).Id;
            BareMetalOutcome removed = await kubeadm.RemoveMachineAsync(tenantId, clusterId, workerId);
            removed.Succeeded.Should().BeTrue(removed.Message);

            BareMetalOutcome rejoined = await kubeadm.AddMachineAsync(tenantId, clusterId, worker, BareMetalMachineRole.Worker, fingerprint: null);
            output.WriteLine($"the worker removed and added again: {rejoined.Message}");
            rejoined.Succeeded.Should().BeTrue(rejoined.Message);
            (await KubeletsAsync([worker]))[worker].Should().Be(To);
        }
        finally
        {
            // A run that went wrong is easier to understand with the machines as it left
            // them. ENTKUBE_KEEP_CLUSTER leaves the cluster standing for a person to look at.

            if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("ENTKUBE_KEEP_CLUSTER")))
            {
                BareMetalOutcome down = await kubeadm.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
                down.Succeeded.Should().BeTrue(down.Message);
            }
        }
    }

    /// <summary>
    /// Run pass after pass, as the host does, until the cluster says no upgrade is running
    /// any more. After each pass the machines are asked which kubelet they have: the one
    /// that changed is the one that pass upgraded, and the list of those is the order the
    /// run really took. Gives up after an hour, by a stopwatch.
    /// </summary>
    private async Task<List<string>> RunUntilOverAsync(KubernetesUpgrade upgrading, Guid clusterId, string[] addresses)
    {
        Stopwatch running = Stopwatch.StartNew();
        Dictionary<string, string> kubelets = await KubeletsAsync(addresses);
        List<string> order = [];

        while ((await StoredAsync(clusterId)).KubernetesUpgradeStartedAt is not null)
        {
            running.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(60), "an upgrade of four machines does not take this long");
            Stopwatch pass = Stopwatch.StartNew();
            await upgrading.RunOnceAsync(DateTime.UtcNow);

            Dictionary<string, string> now = await KubeletsAsync(addresses);
            List<string> upgraded = addresses.Where(a => now[a] != kubelets[a]).ToList();
            upgraded.Count.Should().BeLessThanOrEqualTo(1, "a pass takes one machine and waits for it");

            foreach (string address in upgraded)
            {
                output.WriteLine($"  {address} in {pass.Elapsed:m\\:ss}");
            }

            order.AddRange(upgraded);
            kubelets = now;

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        return order;
    }

    /// <summary>The Kubernetes release of the kubelet on each machine, as the machine itself says.</summary>
    private async Task<Dictionary<string, string>> KubeletsAsync(string[] addresses)
    {
        Dictionary<string, string> kubelets = [];

        foreach (string address in addresses)
        {
            ShellAnswer answer = await OnAsync(address, "kubelet --version");
            answer.Succeeded.Should().BeTrue(answer.Said);
            kubelets[address] = answer.Output.Trim().Split(' ')[^1].TrimStart('v');
        }

        return kubelets;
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
