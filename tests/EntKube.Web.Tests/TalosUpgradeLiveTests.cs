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
/// Upgrading Talos on the machines of a cluster, on real machines with the real
/// <c>talosctl</c> and <c>kubectl</c>. The machines are installed with an older release than
/// the one EntKube works with, and then: is an upgrade whose image cannot be fetched refused
/// with the machine untouched, is one machine upgraded when asked by hand, and does an
/// upgrade of all machines take the others in order and leave the one that is already there
/// alone?
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_UPGRADE_TEST_MACHINES</c> lists four addresses of
/// machines that are waiting for a configuration: three become control planes, the fourth a
/// worker. <c>ENTKUBE_TALOS_UPGRADE_TEST_FROM</c> names the release they are installed with
/// (<c>v1.14.6</c> when unset); it must be one that <see cref="BareMetalPlan.TalosVersion"/>
/// may follow. <c>ENTKUBE_TALOS_UPGRADE_TEST_DISK</c> names the disk Talos installs to
/// (<c>/dev/vda</c> when unset), <c>ENTKUBE_TALOSCTL</c> the binary when it is not on the path.</para>
///
/// <para>The passes are called by the test, one after the other, the way the host calls them
/// every fifteen seconds. The timer itself is not part of this.</para>
/// </summary>
public sealed class TalosUpgradeLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_UPGRADE_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Disk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_UPGRADE_TEST_DISK") ?? "/dev/vda";

    private static string From => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_UPGRADE_TEST_FROM") ?? "v1.14.6";

    private const string Installer = "factory.talos.dev/metal-installer/" + BareMetalPlan.StockTalosSchematic;

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task Machines_on_an_older_release_are_upgraded_one_by_hand_and_the_rest_in_order()
    {
        if (Machines.Length < 4)
        {
            return;
        }

        string to = BareMetalPlan.TalosVersion;

        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("talos-upgrade-live-test");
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

        // ── Three control planes and a worker, installed to their disks with the older release.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-upgrade", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 3,
            InstallDisk: Disk, FirstMachineAddress: Machines[0], FirstMachineFingerprint: null, RegistryMirrors: [],
            InstallImage: $"{Installer}:{From}"));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        foreach (string address in Machines[1..3])
        {
            BareMetalOutcome joined = await talos.AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null, withoutSnapshot: true);
            joined.Succeeded.Should().BeTrue(joined.Message);
        }

        BareMetalOutcome worker = await talos.AddMachineAsync(tenantId, clusterId, Machines[3], BareMetalMachineRole.Worker, null);
        worker.Succeeded.Should().BeTrue(worker.Message);

        IReadOnlyDictionary<string, string?> atFirst = await talos.TalosVersionsAsync(tenantId, clusterId);
        output.WriteLine($"installed: {Said(atFirst)}");
        atFirst.Should().HaveCount(4).And.OnlyContain(v => v.Value == From);

        (await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, DateTime.UtcNow)).Should().Be(4);
        Guid workerId = (await StoredAsync(clusterId)).Machines.Single(m => m.Address == Machines[3]).Id;

        // ── An image that does not exist. The cluster is told it was installed from one, so
        // the image for the new release is looked for beside it and is not there. The machine
        // must be as it was, its node open, and the cluster free for the next change.

        await SetInstallImageAsync(clusterId, $"factory.talos.dev/metal-installer/{new string('0', 64)}:{From}");

        Stopwatch took = Stopwatch.StartNew();
        BareMetalOutcome noImage = await talos.UpgradeMachineAsync(tenantId, clusterId, workerId, DateTime.UtcNow);
        output.WriteLine($"no such image [{took.Elapsed:m\\:ss}]: {noImage.Message}");

        noImage.Succeeded.Should().BeFalse();
        noImage.Message.Should().Contain($"{Machines[3]} was not upgraded");
        (await talos.TalosVersionsAsync(tenantId, clusterId))[Machines[3]].Should().Be(From);
        (await StoredAsync(clusterId)).ChangeInProgress.Should().BeNull();

        await SetInstallImageAsync(clusterId, $"{Installer}:{From}");

        // ── The worker, by hand.

        took.Restart();
        BareMetalOutcome byHand = await talos.UpgradeMachineAsync(tenantId, clusterId, workerId, DateTime.UtcNow);
        output.WriteLine($"by hand [{took.Elapsed:m\\:ss}]: {byHand.Message}");

        byHand.Succeeded.Should().BeTrue(byHand.Message);
        byHand.Message.Should().Contain($"upgraded from Talos {From} to {to}");
        (await talos.TalosVersionsAsync(tenantId, clusterId))[Machines[3]].Should().Be(to);
        (await StoredAsync(clusterId)).InstallImage.Should().Be($"{Installer}:{to}", "machines added from now on are installed with the new release");

        // Asked again, it is refused, and the machine is not restarted for nothing.

        BareMetalCluster afterHand = await StoredAsync(clusterId);
        DateTime workersCertificate = afterHand.Machines.Single(m => m.Id == workerId).KubeletCertificateExpiresAt!.Value;

        BareMetalOutcome again = await talos.UpgradeMachineAsync(tenantId, clusterId, workerId, DateTime.UtcNow);
        output.WriteLine($"again: {again.Message}");
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain($"already runs Talos {to}");

        // ── All of them. The worker is first in line and already there; the three control
        // planes follow, one at a time.

        BareMetalOutcome asked = await rolling.AskAsync(tenantId, clusterId, withoutMovingWork: false, DateTime.UtcNow, upgrade: true);
        output.WriteLine(asked.Message);
        asked.Succeeded.Should().BeTrue(asked.Message);

        took.Restart();
        await RunUntilOverAsync(rolling, clusterId);

        BareMetalCluster after = await StoredAsync(clusterId);
        output.WriteLine($"all [{took.Elapsed:m\\:ss}]: {after.RestartAllNote}");
        after.RestartAllNote.Should().StartWith($"Every machine runs Talos {to} now");
        after.Machines.Should().OnlyContain(m => m.RestartQueuedAt == null);
        after.ChangeInProgress.Should().BeNull();

        IReadOnlyDictionary<string, string?> atLast = await talos.TalosVersionsAsync(tenantId, clusterId);
        output.WriteLine($"now: {Said(atLast)}");
        atLast.Should().HaveCount(4).And.OnlyContain(v => v.Value == to);

        // A machine that was upgraded started anew, and its kubelet has a new certificate.
        // The worker's is the one it had: it was passed over.

        await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, DateTime.UtcNow.AddDays(2));
        BareMetalCluster looked = await StoredAsync(clusterId);

        looked.Machines.Single(m => m.Id == workerId).KubeletCertificateExpiresAt.Should().Be(workersCertificate, "the worker already ran the release and was left alone");

        foreach (string address in Machines[0..3])
        {
            DateTime had = afterHand.Machines.Single(m => m.Address == address).KubeletCertificateExpiresAt!.Value;
            looked.Machines.Single(m => m.Address == address).KubeletCertificateExpiresAt.Should().BeAfter(had, $"{address} really started anew");
        }

        ControlPlaneView whole = await talos.ObserveControlPlaneAsync(tenantId, clusterId);
        whole.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);
    }

    private static string Said(IReadOnlyDictionary<string, string?> versions) =>
        string.Join(", ", versions.OrderBy(v => v.Key).Select(v => $"{v.Key} {v.Value ?? "no answer"}"));

    private async Task SetInstallImageAsync(Guid clusterId, string image)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        await db.BareMetalClusters.Where(b => b.ClusterId == clusterId).ExecuteUpdateAsync(set => set.SetProperty(b => b.InstallImage, image));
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
            running.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(40), "an upgrade of four machines does not take this long");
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
