using System.Diagnostics;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The watch over the kubelet's own certificate, on real Talos machines with the real
/// <c>talosctl</c>: does EntKube read the right day off each machine, and does it see the new
/// day after a machine was started again?
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_KUBELET_TEST_MACHINES</c> lists two addresses of
/// machines that are waiting for a configuration (the first becomes the control plane, the
/// second a worker), and <c>ENTKUBE_TALOS_KUBELET_TEST_RESTART</c> holds a command that
/// starts the second machine again (on the container rig: <c>docker restart ek-m2</c>).
/// <c>ENTKUBE_TALOSCTL</c> names the binary when it is not on the path.</para>
///
/// <para>What this cannot show is the advisor going quiet after a restart: a certificate made
/// today runs out only minutes after the one it replaces, and nobody can wait a year for the
/// difference to matter. It shows that the day EntKube holds moves when the machine's does.</para>
/// </summary>
public sealed class TalosKubeletCertificateLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_KUBELET_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Restart => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_KUBELET_TEST_RESTART") ?? "";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();

    public void Dispose()
    {
        testDb.Dispose();
    }

    [Fact]
    public async Task The_day_each_machines_kubelet_certificate_runs_out_is_read_and_follows_a_restart()
    {
        if (Machines.Length < 2 || Restart.Length == 0)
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

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, new InMemorySnapshotStore(),
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        TalosKubeletCertificateWatch watch = new TalosKubeletCertificateWatch(testDb.Factory, talos, NullLogger<TalosKubeletCertificateWatch>.Instance);

        // ── A control plane and a worker.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-kubelet", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: null, FirstMachineAddress: Machines[0], FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        BareMetalOutcome joined = await talos.AddMachineAsync(tenantId, clusterId, Machines[1], BareMetalMachineRole.Worker, null);
        joined.Succeeded.Should().BeTrue(joined.Message);

        // ── Today the watch reads a day about a year off from each machine, and nobody is told.

        DateTime today = DateTime.UtcNow;
        await watch.RunOnceAsync(today);

        BareMetalCluster looked = await StoredAsync(clusterId);
        looked.Machines.Should().HaveCount(2);

        foreach (BareMetalMachine machine in looked.Machines)
        {
            machine.KubeletCertificateCheckedAt.Should().Be(today, $"{machine.Address} should have been looked at");
            machine.KubeletCertificateExpiresAt.Should().BeCloseTo(today.AddYears(1), TimeSpan.FromDays(1), "the kubelet's own certificate lasts a year");
            output.WriteLine($"{machine.Address} ({machine.Role}): runs out {machine.KubeletCertificateExpiresAt:yyyy-MM-dd HH:mm:ss} UTC");
        }

        CertificateWatch.KubeletsThatNeedARestart(looked, today).Should().BeEmpty();

        // ── Eleven months on, by those same days, a person is told about both machines.

        DateTime later = today.AddDays(340);
        CertificateWatch.KubeletsThatNeedARestart(looked, later).Select(m => m.Address).Should().BeEquivalentTo(Machines[..2]);

        // ── The worker is started again. EntKube then reads a later day off it, and the same
        // day as before off the control plane, which was left running.

        DateTime workerBefore = looked.Machines.Single(m => m.Address == Machines[1]).KubeletCertificateExpiresAt!.Value;
        DateTime controlPlaneBefore = looked.Machines.Single(m => m.Address == Machines[0]).KubeletCertificateExpiresAt!.Value;

        string[] command = Restart.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        using (Process restarter = Process.Start(command[0], command[1..]))
        {
            await restarter.WaitForExitAsync();
            restarter.ExitCode.Should().Be(0, "the rig must be able to start the machine again");
        }

        // A machine a person was told about is looked at on every pass, so the watch is simply
        // run again until the worker is back and shows its new day. Timed with a Stopwatch:
        // a computer that sleeps mid-run moves the wall clock, not this.

        Stopwatch waiting = Stopwatch.StartNew();
        DateTime workerAfter = workerBefore;

        while (workerAfter == workerBefore && waiting.Elapsed < TimeSpan.FromMinutes(5))
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            await watch.RunOnceAsync(later);
            workerAfter = (await StoredAsync(clusterId)).Machines.Single(m => m.Address == Machines[1]).KubeletCertificateExpiresAt!.Value;
        }

        output.WriteLine($"{Machines[1]} after it was started again: runs out {workerAfter:yyyy-MM-dd HH:mm:ss} UTC (seen {waiting.Elapsed:m\\:ss} after the restart)");
        workerAfter.Should().BeAfter(workerBefore, "starting the machine again has Talos make the kubelet a new certificate");

        BareMetalCluster after = await StoredAsync(clusterId);
        after.Machines.Single(m => m.Address == Machines[0]).KubeletCertificateExpiresAt.Should().Be(controlPlaneBefore, "the control plane was not restarted");
        after.Machines.Single(m => m.Address == Machines[1]).KubeletCertificateCheckedAt.Should().Be(later);
    }

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }
}
