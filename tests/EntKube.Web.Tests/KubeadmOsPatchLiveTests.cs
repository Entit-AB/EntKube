using System.Diagnostics;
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
/// The report of operating-system patches, on real machines over real SSH: does a machine's
/// answer agree with what apt says on the machine, does asking change anything there, and
/// does a machine that waits for a restart stop saying so once it was restarted from EntKube?
///
/// <para>A no-op unless <c>ENTKUBE_OS_PATCH_TEST_MACHINES</c> lists two machines (a control
/// plane and a worker) and <c>ENTKUBE_KUBEADM_TEST_KEY</c> names the SSH key.</para>
///
/// <para>The watch is called by the test the way its host calls it every hour. The timer
/// itself is not part of this.</para>
/// </summary>
public sealed class KubeadmOsPatchLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_OS_PATCH_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string Release => System.Environment.GetEnvironmentVariable("ENTKUBE_OS_PATCH_TEST_KUBERNETES") ?? "1.37.3";

    private static bool Enabled => !string.IsNullOrWhiteSpace(Machines) && !string.IsNullOrWhiteSpace(KeyPath);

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
    public async Task The_machines_of_a_kubeadm_cluster_say_which_patches_wait_and_a_restart_from_EntKube_clears_the_wait_for_one()
    {
        if (!Enabled)
        {
            return;
        }

        string[] addresses = Machines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        addresses.Should().HaveCount(2, "the test needs a control plane and a worker");
        string controlPlane = addresses[0];
        string worker = addresses[1];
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
        unattended = gate.DeclareUnattended("kubeadm-os-patch-live-test");
        KubernetesProxyClientPool pool = new(NullLogger<KubernetesProxyClientPool>.Instance);
        KubernetesClientFactory k8s = new(gate, pool);
        ComponentLifecycleService lifecycle = TestServices.BuildLifecycle(testDb, k8s, gate: gate);

        NodeManagementService nodes = new NodeManagementService(
            testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new ClusterClientFactory(testDb.Factory, k8s, pool), NullLogger<NodeManagementService>.Instance);

        KubeadmClusterService kubeadm = new KubeadmClusterService(
            testDb.Factory, vault, shell, store,
            (tenant, cluster, ct) => InstallPodNetworkAsync(lifecycle, tenant, cluster),
            nodes.EmptyNodeAtAsync, nodes.ReopenNodeAtAsync, NullLogger<KubeadmClusterService>.Instance);

        KubeadmOsPatchWatch watch = new KubeadmOsPatchWatch(testDb.Factory, kubeadm, NullLogger<KubeadmOsPatchWatch>.Instance);

        // ── A control plane and a worker.

        BareMetalOutcome created = await kubeadm.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-os-patches", $"https://{controlPlane}:6443", Release, ControlPlanes: 1,
            FirstMachineAddress: controlPlane, FirstMachineFingerprint: null, RegistryMirrors: [],
            SshUser: User, SshPort: 22, SshPrivateKey: sshKey));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        try
        {
            BareMetalOutcome joined = await kubeadm.AddMachineAsync(tenantId, clusterId, worker, BareMetalMachineRole.Worker, fingerprint: null);
            joined.Succeeded.Should().BeTrue(joined.Message);

            // ── What each machine says by itself, before EntKube asks: apt's own list of
            // what can be upgraded, and what is installed.

            Dictionary<string, (int Upgradable, int Security, string Installed)> byHand = [];

            foreach (string address in addresses)
            {
                byHand[address] = await AptSaysAsync(address);
                output.WriteLine($"{address} by hand: {byHand[address].Upgradable} can be upgraded, {byHand[address].Security} from a security source");
            }

            // ── The watch comes by.

            Stopwatch asking = Stopwatch.StartNew();
            DateTime first = DateTime.UtcNow;
            await watch.RunOnceAsync(first);
            output.WriteLine($"both machines asked in {asking.Elapsed.TotalSeconds:0.0} s");

            BareMetalCluster seen = await StoredAsync(clusterId);

            foreach (BareMetalMachine machine in seen.Machines.OrderBy(m => m.Address, StringComparer.Ordinal))
            {
                output.WriteLine($"{machine.Address}: {OsPatchWatch.InWords(machine)}; lists from {machine.OsPackageListsFrom:yyyy-MM-dd HH:mm}; caveat: {OsPatchWatch.Caveat(machine, first) ?? "none"}");
                machine.OsPatchesCheckedAt.Should().Be(first, "the machine answered");
                machine.OsPackageListsFrom.Should().NotBeNull("the machine can say when it last asked for new lists");
                machine.OsPackageListsFrom!.Value.Should().BeBefore(DateTime.UtcNow.AddMinutes(1)).And.BeAfter(DateTime.UtcNow.AddYears(-1));
                machine.OsSecurityPatchesWaiting.Should().Be(byHand[machine.Address].Security, "apt named as many from a security source when asked by hand");
                machine.OsPatchesWaiting.Should().BeGreaterThanOrEqualTo(machine.OsSecurityPatchesWaiting!.Value);
            }

            // ── Asking changed nothing on the machines: the same packages are installed.

            foreach (string address in addresses)
            {
                (await AptSaysAsync(address)).Installed.Should().Be(byHand[address].Installed, $"asking installs nothing on {address}");
            }

            // ── The worker is told by a package that it needs a restart. That is all a
            // package does to say so: it leaves this file.

            (await OnAsync(worker, "sudo touch /var/run/reboot-required")).Succeeded.Should().BeTrue();

            BareMetalOutcome asked = await kubeadm.LookAtOsPatchesNowAsync(tenantId, clusterId, DateTime.UtcNow);
            output.WriteLine($"asked again by hand: {asked.Message}");
            asked.Succeeded.Should().BeTrue(asked.Message);
            asked.Message.Should().Contain("2 of 2 machines answered");

            BareMetalCluster waiting = await StoredAsync(clusterId);
            waiting.Machines.Single(m => m.Address == worker).OsRestartNeeded.Should().BeTrue();
            OsPatchWatch.MachinesThatNeedAPerson(waiting).Select(m => m.Address).Should().Contain(worker);
            output.WriteLine($"the worker now: {OsPatchWatch.InWords(waiting.Machines.Single(m => m.Address == worker))}");

            // ── The operator restarts it with the button, and the watch comes by within
            // the hour. A machine somebody was told about is asked every time.

            Stopwatch restarting = Stopwatch.StartNew();
            Guid workerId = waiting.Machines.Single(m => m.Address == worker).Id;
            BareMetalOutcome restarted = await kubeadm.RestartMachineAsync(tenantId, clusterId, workerId);
            output.WriteLine($"restart [{restarting.Elapsed:m\\:ss}]: {restarted.Message}");
            restarted.Succeeded.Should().BeTrue(restarted.Message);

            DateTime later = DateTime.UtcNow.AddMinutes(30);
            await watch.RunOnceAsync(later);

            BareMetalCluster after = await StoredAsync(clusterId);
            BareMetalMachine workerAfter = after.Machines.Single(m => m.Address == worker);
            output.WriteLine($"the worker after its restart: {OsPatchWatch.InWords(workerAfter)}");
            workerAfter.OsPatchesCheckedAt.Should().Be(later, "a machine somebody was told about is asked every time the watch comes by");
            workerAfter.OsRestartNeeded.Should().BeFalse("the restart brought what was installed into use");
        }
        finally
        {
            BareMetalOutcome down = await kubeadm.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
            down.Succeeded.Should().BeTrue(down.Message);
        }
    }

    /// <summary>
    /// What apt on the machine says when asked another way than EntKube asks: how many
    /// packages it lists as upgradable, how many of those from a security source, and a
    /// fingerprint of everything installed, to see that nothing changed.
    /// </summary>
    private async Task<(int Upgradable, int Security, string Installed)> AptSaysAsync(string address)
    {
        ShellAnswer list = await OnAsync(address, "apt list --upgradable 2> /dev/null | grep -c / || true");
        list.Succeeded.Should().BeTrue(list.Said);

        ShellAnswer security = await OnAsync(address, "sudo apt-get -s dist-upgrade | grep '^Inst ' | grep -ci security || true");
        security.Succeeded.Should().BeTrue(security.Said);

        ShellAnswer installed = await OnAsync(address, "dpkg-query -W -f '${Package} ${Version}\\n' | sha256sum | cut -c1-16");
        installed.Succeeded.Should().BeTrue(installed.Said);

        return (int.Parse(list.Output.Trim()), int.Parse(security.Output.Trim()), installed.Output.Trim());
    }

    private Task<ShellAnswer> OnAsync(string address, string script) =>
        shell.RunAsync(new SshMachine(address, 22, User, sshKey, null), script, TimeSpan.FromSeconds(120), CancellationToken.None);

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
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
