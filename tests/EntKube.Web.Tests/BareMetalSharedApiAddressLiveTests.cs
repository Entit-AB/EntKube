using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// A cluster on real machines whose API address is no machine's own: the control planes share
/// it, and when the machine that holds it loses power, another one answers there.
///
/// <para>The same story is told on both kinds of machine. It is a no-op unless these are set:</para>
/// <list type="bullet">
/// <item><c>ENTKUBE_SHARED_API_TEST_ADDRESS</c>: a free address on the machines' own network,
/// reachable from where this test runs, which must be on that network too (the test reads
/// its own neighbour table to see which machine holds the address);</item>
/// <item><c>ENTKUBE_SHARED_API_TEST_POWER_OFF</c>: a command that cuts the power of the machine
/// whose address replaces <c>{address}</c> in it;</item>
/// <item>four machines, given the way <see cref="BareMetalSeamlessLiveTests"/> is given them:
/// the three <c>ENTKUBE_KUBEADM_TEST_*</c> variables, or <c>ENTKUBE_TALOS_TEST_MACHINES</c>.</item>
/// </list>
///
/// <para>One of the four machines is switched off and stays off. The other three are left as
/// they were found.</para>
/// </summary>
public sealed partial class BareMetalSharedApiAddressLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string? TalosMachines => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_TEST_MACHINES");
    private static string TalosDisk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_TEST_DISK") ?? "/dev/vda";
    private static string? SharedAddress => System.Environment.GetEnvironmentVariable("ENTKUBE_SHARED_API_TEST_ADDRESS");
    private static string? PowerOff => System.Environment.GetEnvironmentVariable("ENTKUBE_SHARED_API_TEST_POWER_OFF");

    private static bool Asked => !string.IsNullOrWhiteSpace(SharedAddress) && !string.IsNullOrWhiteSpace(PowerOff);

    private static bool KubeadmEnabled => Asked && !string.IsNullOrWhiteSpace(Machines) && !string.IsNullOrWhiteSpace(KeyPath);

    private static bool TalosEnabled => Asked && !string.IsNullOrWhiteSpace(TalosMachines);

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly InMemorySnapshotStore store = new();
    private readonly SshMachineShell shell = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_kubeadm_cluster_keeps_its_API_address_when_the_machine_holding_it_loses_power()
    {
        if (!KubeadmEnabled)
        {
            return;
        }

        string[] addresses = Machines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string sshKey = await File.ReadAllTextAsync(KeyPath!);

        await TheStoryAsync(addresses, (environmentId, first) => door => door.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-shared", $"https://{SharedAddress}:6443", "1.37.3", ControlPlanes: 3,
            FirstMachineAddress: first, FirstMachineFingerprint: null, RegistryMirrors: [],
            SshUser: User, SshPort: 22, SshPrivateKey: sshKey,
            SharedApiAddress: true)));
    }

    [Fact]
    public async Task A_Talos_cluster_keeps_its_API_address_when_the_machine_holding_it_loses_power()
    {
        if (!TalosEnabled)
        {
            return;
        }

        string[] addresses = TalosMachines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        await TheStoryAsync(addresses, (environmentId, first) => door => door.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-shared", $"https://{SharedAddress}:6443", "1.37.1", ControlPlanes: 3,
            InstallDisk: TalosDisk, FirstMachineAddress: first, FirstMachineFingerprint: null, RegistryMirrors: [],
            SharedApiAddress: true)));
    }

    /// <summary>
    /// The story both kinds of machine tell: a free address is asked for once, the cluster
    /// answers there from its first machine on, and goes on answering there when the machine
    /// that holds the address is gone.
    /// </summary>
    private async Task TheStoryAsync(
        string[] addresses, Func<Guid, string, Func<BareMetalClusters, Task<BareMetalOutcome>>> create)
    {
        addresses.Should().HaveCount(4, "the test needs three control planes and a worker");
        string shared = SharedAddress!;
        string first = addresses[0];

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
        unattended = gate.DeclareUnattended("bare-metal-shared-api-address-live-test");
        KubernetesClientFactory k8s = new(gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ComponentLifecycleService lifecycle = TestServices.BuildLifecycle(testDb, k8s, gate: gate);

        // The door the pages use, with both real services behind it and the real knock on the
        // address in front of it.

        KubeadmClusterService kubeadm = new KubeadmClusterService(
            testDb.Factory, vault, shell, store,
            (tenant, cluster, ct) => InstallPodNetworkAsync(lifecycle, tenant, cluster),
            NodeWork.StaysWhereItIs, NodeWork.NothingToReopen, NullLogger<KubeadmClusterService>.Instance);

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, store,
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        BareMetalClusters door = new BareMetalClusters(
            talos, kubeadm, new BareMetalEssentialsInstaller(testDb.Factory, new ClusterBlueprintService(testDb.Factory)),
            new RollingRestart(testDb.Factory, talos, kubeadm, NullLogger<RollingRestart>.Instance), TcpKnock.SomethingAnswersAsync);

        // ── Before anything exists, nobody is at the address.

        (await TcpKnock.SomethingAnswersAsync(shared, 6443, CancellationToken.None))
            .Should().BeFalse($"{shared} has to be free for this test");

        // ── Asked once: the cluster is created with an API address that is no machine's own.

        Stopwatch building = Stopwatch.StartNew();
        BareMetalOutcome created = await create(environmentId, first)(door);
        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;
        output.WriteLine($"created on {first} after {building.Elapsed:m\\:ss}");

        try
        {
            // ── It answers there from outside the cluster, with one control plane.

            string kubeconfig = await KubeconfigAsync(vault, clusterId);
            kubeconfig.Should().Contain($"https://{shared}:6443", "everybody is handed the shared address, not a machine's");
            (await NodesAsync(k8s, kubeconfig)).Should().NotBeNull("the API should answer at the shared address");
            (await HolderAsync(shared, addresses)).Should().Be(first);

            // ── Two more control planes and a worker join through that address.

            foreach (string address in addresses[1..3])
            {
                BareMetalOutcome joined = await door.AddMachineAsync(
                    tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, fingerprint: null, withoutSnapshot: true);

                joined.Succeeded.Should().BeTrue(joined.Message);
            }

            BareMetalOutcome worker = await door.AddMachineAsync(tenantId, clusterId, addresses[3], BareMetalMachineRole.Worker, fingerprint: null);
            worker.Succeeded.Should().BeTrue(worker.Message);
            output.WriteLine($"three control planes and a worker after {building.Elapsed:m\\:ss}");

            // ── Somebody who asks for a second cluster at the same address is told it is taken,
            // before any machine of theirs is touched.

            BareMetalOutcome second = await create(environmentId, "192.0.2.1")(door);
            second.Succeeded.Should().BeFalse();
            second.Message.Should().Contain($"already answers at {shared}");

            // ── The machine that holds the address loses power.

            string holder = await WaitForAsync("a machine to hold the address", () => HolderAsync(shared, addresses));
            addresses[..3].Should().Contain(holder, "only a control plane may hold the API address");
            output.WriteLine($"{holder} holds {shared}; cutting its power");

            await RunAsync("/bin/sh", ["-c", PowerOff!.Replace("{address}", holder)]);
            Stopwatch dark = Stopwatch.StartNew();

            // ── Another control plane answers at the same address. Nobody was told a new one.

            string heir = await WaitForAsync("another control plane to take the address over", async () =>
            {
                string? now = await HolderAsync(shared, addresses);
                return now is not null && now != holder && await NodesAsync(k8s, kubeconfig) is not null ? now : null;
            });

            output.WriteLine($"{heir} answers at {shared} {dark.Elapsed.TotalSeconds:F0} s after the power cut");
            addresses[..3].Should().Contain(heir);
            dark.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(3), "a cluster that is unreachable for longer than that has not kept its address");

            // ── The lost control plane is removed through the door, which talks to the
            // cluster through the same address.

            Guid lostId;

            using (ApplicationDbContext db = testDb.CreateContext())
            {
                lostId = await db.BareMetalMachines.Where(m => m.Address == holder).Select(m => m.Id).SingleAsync();
            }

            BareMetalOutcome removed = await door.RemoveMachineAsync(tenantId, clusterId, lostId, withoutSnapshot: true);
            removed.Succeeded.Should().BeTrue(removed.Message);

            ControlPlaneView view = await door.ObserveControlPlaneAsync(tenantId, clusterId);
            view.Problem.Should().BeNull();
            view.Members.Select(m => m.Address).Should().BeEquivalentTo(addresses[..3].Where(a => a != holder));
            (await NodesAsync(k8s, kubeconfig)).Should().NotBeNull();
        }
        finally
        {
            // ── Taken down, whatever happened above.

            BareMetalOutcome down = await door.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
            down.Succeeded.Should().BeTrue(down.Message);
        }

        // ── With the cluster gone, nobody is at the address any more.

        await WaitForAsync("the address to be free again", async () =>
            await TcpKnock.SomethingAnswersAsync(shared, 6443, CancellationToken.None) ? null : "free");
    }

    /// <summary>The names of the cluster's nodes as the API at the shared address lists them, or null when it does not answer.</summary>
    private static async Task<string?> NodesAsync(KubernetesClientFactory k8s, string kubeconfig)
    {
        try
        {
            using CancellationTokenSource patience = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using JsonDocument nodes = JsonDocument.Parse(await k8s.GetJsonAsync("nodes", "default", kubeconfig, ct: patience.Token));

            return nodes.RootElement.TryGetProperty("items", out JsonElement items)
                ? string.Join(",", items.EnumerateArray().Select(n => n.GetProperty("metadata").GetProperty("name").GetString()))
                : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Which machine holds the shared address right now, as this computer's own network sees
    /// it: the machine whose network card answers for the address. Null when nobody does.
    /// </summary>
    private static async Task<string?> HolderAsync(string shared, string[] machines)
    {
        // Knocking makes this computer ask the network who has each address.

        await TcpKnock.SomethingAnswersAsync(shared, 6443, CancellationToken.None);

        foreach (string machine in machines)
        {
            await TcpKnock.SomethingAnswersAsync(machine, 6443, CancellationToken.None);
        }

        Dictionary<string, string> cardOf = [];

        foreach (Match line in NeighbourLine().Matches(await RunAsync("ip", ["-4", "neigh", "show"])))
        {
            cardOf[line.Groups["address"].Value] = line.Groups["card"].Value;
        }

        return cardOf.TryGetValue(shared, out string? card)
            ? machines.FirstOrDefault(m => cardOf.GetValueOrDefault(m) == card)
            : null;
    }

    [GeneratedRegex(@"^(?<address>[0-9.]+) .*lladdr (?<card>[0-9a-f:]{17}) (?!FAILED)", RegexOptions.Multiline)]
    private static partial Regex NeighbourLine();

    private static async Task<string> RunAsync(string program, string[] arguments)
    {
        ProcessStartInfo start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string said = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        return said;
    }

    /// <summary>The administrator's kubeconfig the cluster's service put in the vault when it built the cluster.</summary>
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

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw new TimeoutException($"Waited {Patience} for {what}.");
    }
}
