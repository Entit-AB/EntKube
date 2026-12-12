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
/// Restarting every machine of a Talos cluster one at a time, on real machines with the real
/// <c>talosctl</c> and <c>kubectl</c>: is every machine restarted once, in order, with the
/// cluster whole in between, and does the run end at the first machine that may not be
/// restarted and leave the rest alone?
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_ROLLING_TEST_MACHINES</c> lists four addresses of
/// machines that are waiting for a configuration: three become control planes, the fourth a
/// worker. They must be able to restart themselves (virtual machines or real ones).
/// <c>ENTKUBE_TALOS_ROLLING_TEST_DISK</c> names the disk Talos installs to (<c>/dev/vda</c>
/// when unset), <c>ENTKUBE_TALOSCTL</c> the binary when it is not on the path. When
/// <c>ENTKUBE_TALOS_ROLLING_TEST_POWER_OFF</c> holds a command that switches the third
/// machine off, the run that has to stop is tried as well.</para>
///
/// <para>The passes are called by the test, one after the other, the way the host calls them
/// every fifteen seconds. The timer itself is not part of this.</para>
/// </summary>
public sealed class TalosRollingRestartLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_ROLLING_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Disk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_ROLLING_TEST_DISK") ?? "/dev/vda";

    private static string PowerOff => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_ROLLING_TEST_POWER_OFF") ?? "";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task Every_machine_is_restarted_once_in_order_and_a_run_stops_at_the_first_machine_that_may_not_be_restarted()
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
        unattended = gate.DeclareUnattended("talos-rolling-restart-live-test");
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

        RollingRestart rolling = new RollingRestart(testDb.Factory, talos, noKubeadm, NullLogger<RollingRestart>.Instance);

        // ── Three control planes and a worker, installed to their disks.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-rolling", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 3,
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

        (await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, DateTime.UtcNow)).Should().Be(4);
        Dictionary<string, DateTime> before = (await StoredAsync(clusterId)).Machines.ToDictionary(m => m.Address, m => m.KubeletCertificateExpiresAt!.Value);

        // ── All four, with the work moved off each first. The passes are run until the run
        // says it is over; each pass restarts one machine and waits for it.

        BareMetalOutcome asked = await rolling.AskAsync(tenantId, clusterId, withoutMovingWork: false, DateTime.UtcNow);
        output.WriteLine(asked.Message);
        asked.Succeeded.Should().BeTrue(asked.Message);

        Stopwatch took = Stopwatch.StartNew();
        await RunUntilOverAsync(rolling, clusterId);

        BareMetalCluster after = await StoredAsync(clusterId);
        output.WriteLine($"first run [{took.Elapsed:m\\:ss}]: {after.RestartAllNote}");
        after.RestartAllNote.Should().StartWith("Every machine was restarted");
        after.Machines.Should().OnlyContain(m => m.RestartQueuedAt == null);
        after.ChangeInProgress.Should().BeNull();

        foreach (BareMetalMachine machine in after.Machines)
        {
            machine.KubeletCertificateExpiresAt.Should().BeAfter(before[machine.Address], $"{machine.Address} really started anew");
        }

        // The order they were taken in is the order their new certificates were read in.

        List<string> order = after.Machines.OrderBy(m => m.KubeletCertificateCheckedAt).Select(m => m.Address).ToList();
        output.WriteLine($"order: {string.Join(", ", order)}");
        order.Should().Equal(Machines[3], Machines[0], Machines[1], Machines[2]);

        ControlPlaneView whole = await talos.ObserveControlPlaneAsync(tenantId, clusterId);
        whole.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);

        if (PowerOff.Length == 0)
        {
            return;
        }

        // ── The third control plane is switched off, and all machines are asked for again.
        // The worker can go. The first control plane cannot: with the third away, restarting
        // it would leave one of three. The run must end there and touch nothing after it.

        string[] command = PowerOff.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        using (Process off = Process.Start(command[0], command[1..]))
        {
            await off.WaitForExitAsync();
            off.ExitCode.Should().Be(0, "the rig must be able to switch the machine off");
        }

        Stopwatch waiting = Stopwatch.StartNew();
        ControlPlaneView limping = await talos.ObserveControlPlaneAsync(tenantId, clusterId);

        while (limping.Members.Count(m => !m.IsHealthy) != 1 && waiting.Elapsed < TimeSpan.FromMinutes(2))
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            limping = await talos.ObserveControlPlaneAsync(tenantId, clusterId);
        }

        limping.Members.Count(m => !m.IsHealthy).Should().Be(1);

        Dictionary<string, DateTime> beforeSecond = (await StoredAsync(clusterId)).Machines.ToDictionary(m => m.Address, m => m.KubeletCertificateExpiresAt!.Value);

        // Without moving the work this time: emptying a node needs nothing from the machine
        // that is off, but the run is about where it stops, not about the work.

        (await rolling.AskAsync(tenantId, clusterId, withoutMovingWork: true, DateTime.UtcNow)).Succeeded.Should().BeTrue();
        took.Restart();
        await RunUntilOverAsync(rolling, clusterId);

        BareMetalCluster stopped = await StoredAsync(clusterId);
        output.WriteLine($"second run [{took.Elapsed:m\\:ss}]: {stopped.RestartAllNote}");
        stopped.RestartAllNote.Should().StartWith($"Stopped at {Machines[0]}").And.Contain("1 of 3");
        stopped.RestartAllNote.Should().Contain($"Not restarted: {Machines[0]}, {Machines[1]}, {Machines[2]}.");
        stopped.Machines.Should().OnlyContain(m => m.RestartQueuedAt == null);
        stopped.ChangeInProgress.Should().BeNull();

        stopped.Machines.Single(m => m.Address == Machines[3]).KubeletCertificateExpiresAt.Should().BeAfter(beforeSecond[Machines[3]], "the worker had its turn before the run stopped");

        await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, DateTime.UtcNow.AddDays(2));
        BareMetalCluster untouched = await StoredAsync(clusterId);

        foreach (string address in Machines[0..2])
        {
            untouched.Machines.Single(m => m.Address == address).KubeletCertificateExpiresAt.Should().Be(beforeSecond[address], $"{address} was not restarted");
        }
    }

    /// <summary>
    /// Run pass after pass, as the host does, until the cluster says no restart of all
    /// machines is running any more. Gives up after forty minutes, by a stopwatch.
    /// </summary>
    private async Task RunUntilOverAsync(RollingRestart rolling, Guid clusterId)
    {
        Stopwatch running = Stopwatch.StartNew();

        while ((await StoredAsync(clusterId)).RestartAllStartedAt is not null)
        {
            running.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(40), "a restart of four machines does not take this long");
            await rolling.RunOnceAsync(DateTime.UtcNow);
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }
}
