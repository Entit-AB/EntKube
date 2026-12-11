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
/// Restarting a machine from EntKube, on real Talos machines with the real <c>talosctl</c>:
/// does the machine really start anew, does EntKube stay until it is back, does a control
/// plane come back voting, and is a restart that would stop the cluster refused?
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_RESTART_TEST_MACHINES</c> lists four addresses of
/// machines that are waiting for a configuration: three become control planes, the fourth a
/// worker. They must be machines that can restart themselves, so virtual machines or real
/// ones, not the container rig. <c>ENTKUBE_TALOS_RESTART_TEST_DISK</c> names the disk Talos
/// installs to (<c>/dev/vda</c> when unset), <c>ENTKUBE_TALOSCTL</c> the binary when it is not
/// on the path. When <c>ENTKUBE_TALOS_RESTART_TEST_POWER_OFF</c> holds a command that switches
/// the third machine off, the refusals are tried as well.</para>
///
/// <para>The proof that a machine started anew is the certificate its kubelet answers with:
/// Talos makes a new one only when the machine starts, so a later last day can come from
/// nothing else.</para>
/// </summary>
public sealed class TalosMachineRestartLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_RESTART_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Disk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_RESTART_TEST_DISK") ?? "/dev/vda";

    private static string PowerOff => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_RESTART_TEST_POWER_OFF") ?? "";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();

    public void Dispose()
    {
        testDb.Dispose();
    }

    [Fact]
    public async Task A_worker_and_each_control_plane_are_restarted_one_at_a_time_and_a_restart_that_would_stop_etcd_is_refused()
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

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, testDb.CreateVaultService(), TalosProcess.RunAsync, new InMemorySnapshotStore(),
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        // ── Three control planes and a worker, installed to their disks.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-restart", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 3,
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

        DateTime today = DateTime.UtcNow;
        (await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, today)).Should().Be(4, "every machine's kubelet certificate can be read");

        // ── The worker, then a control plane that is not the one the cluster's address names,
        // then the one it does name. Each time EntKube must come back only when the machine is
        // running again, with a certificate made after the one it had, and etcd whole.

        foreach (string address in new[] { Machines[3], Machines[1], Machines[0] })
        {
            BareMetalMachine before = await MachineAsync(clusterId, address);
            Stopwatch took = Stopwatch.StartNew();

            BareMetalOutcome restarted = await talos.RestartMachineAsync(tenantId, clusterId, before.Id, today, withoutMovingWork: true);

            output.WriteLine($"{address} ({before.Role}): {restarted.Message} [{took.Elapsed:m\\:ss}]");
            restarted.Succeeded.Should().BeTrue(restarted.Message);

            BareMetalMachine after = await MachineAsync(clusterId, address);
            after.KubeletCertificateExpiresAt.Should().BeAfter(before.KubeletCertificateExpiresAt!.Value, "only a machine that started anew has a newer kubelet certificate");
            after.State.Should().Be(BareMetalMachineState.Member);

            ControlPlaneView view = await talos.ObserveControlPlaneAsync(tenantId, clusterId);
            view.Problem.Should().BeNull();
            view.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner, $"etcd is whole again after {address} came back");

            (await StoredAsync(clusterId)).ChangeInProgress.Should().BeNull();
        }

        // The machines that were left alone kept the certificate they had.

        BareMetalMachine untouched = await MachineAsync(clusterId, Machines[2]);
        await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, today.AddDays(2));
        (await MachineAsync(clusterId, Machines[2])).KubeletCertificateExpiresAt.Should().Be(untouched.KubeletCertificateExpiresAt, "the third control plane was never restarted");

        if (PowerOff.Length == 0)
        {
            return;
        }

        // ── The third control plane is switched off. Two of three still agree, so the cluster
        // answers; a restart of one of those two would leave one of three, and is refused
        // without the machine being touched.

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

        limping.Members.Count(m => !m.IsHealthy).Should().Be(1, "the machine that was switched off is seen as not answering");

        BareMetalMachine second = await MachineAsync(clusterId, Machines[1]);
        BareMetalOutcome refused = await talos.RestartMachineAsync(tenantId, clusterId, second.Id, today, withoutMovingWork: true);

        output.WriteLine($"{Machines[1]} while {Machines[2]} is off: {refused.Message}");
        refused.Succeeded.Should().BeFalse();
        refused.Message.Should().Contain("1 of 3");

        await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, today.AddDays(4));
        (await MachineAsync(clusterId, Machines[1])).KubeletCertificateExpiresAt.Should().Be(second.KubeletCertificateExpiresAt, "a refused restart touches nothing");

        // ── And the machine that is off cannot be asked: EntKube says so instead of waiting.

        BareMetalOutcome silent = await talos.RestartMachineAsync(tenantId, clusterId, (await MachineAsync(clusterId, Machines[2])).Id, today);

        output.WriteLine($"{Machines[2]}, switched off: {silent.Message}");
        silent.Succeeded.Should().BeFalse();
        silent.Message.Should().Contain("does not answer");
        (await StoredAsync(clusterId)).ChangeInProgress.Should().BeNull();
    }

    private async Task<BareMetalMachine> MachineAsync(Guid clusterId, string address) =>
        (await StoredAsync(clusterId)).Machines.Single(m => m.Address == address);

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }
}
