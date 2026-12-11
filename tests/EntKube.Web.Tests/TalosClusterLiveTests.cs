using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The same service as <see cref="TalosClusterServiceTests"/>, against real Talos machines and
/// the real <c>talosctl</c>. This is the test that says whether Talos does what EntKube asks.
///
/// <para>It does nothing unless <c>ENTKUBE_TALOS_TEST_MACHINES</c> lists four addresses of
/// machines that are waiting for a configuration: three become control planes and the fourth a
/// worker. <c>ENTKUBE_TALOSCTL</c> names the binary when it is not on the path. The first
/// address doubles as the API address, so the machines need nothing in front of them.</para>
/// </summary>
public sealed class TalosClusterLiveTests : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));

    public void Dispose()
    {
        testDb.Dispose();
    }

    [Fact]
    public async Task A_cluster_is_built_grown_and_shrunk_on_real_machines()
    {
        if (Machines.Length < 4)
        {
            return;
        }

        // Arrange — a tenant and an environment for the cluster to live in.
        Guid tenantId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        // The snapshots are real ones, taken from the real etcd; only the bucket is pretend.
        InMemorySnapshotStore store = new InMemorySnapshotStore();

        TalosClusterService sut = new TalosClusterService(
            testDb.Factory, testDb.CreateVaultService(), TalosProcess.RunAsync, store,
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        // Act 1 — the first machine becomes a cluster.
        BareMetalOutcome created = await sut.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "live-rig", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 3,
            InstallDisk: null, FirstMachineAddress: Machines[0], FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;
        (await sut.SetSnapshotDestinationAsync(tenantId, clusterId, Guid.NewGuid())).Succeeded.Should().BeTrue();

        // Act 2 — two more control planes, one after the other, then a worker.
        (await sut.AddMachineAsync(tenantId, clusterId, Machines[1], BareMetalMachineRole.ControlPlane, null)).Should().Match<BareMetalOutcome>(o => o.Succeeded, "the second control plane joins");
        (await sut.AddMachineAsync(tenantId, clusterId, Machines[2], BareMetalMachineRole.ControlPlane, null)).Should().Match<BareMetalOutcome>(o => o.Succeeded, "the third control plane joins");
        (await sut.AddMachineAsync(tenantId, clusterId, Machines[3], BareMetalMachineRole.Worker, null)).Should().Match<BareMetalOutcome>(o => o.Succeeded, "the worker joins");

        // Assert — etcd has three healthy voting members, at the three addresses we gave.
        ControlPlaneView full = await sut.ObserveControlPlaneAsync(tenantId, clusterId);
        full.Problem.Should().BeNull();
        full.Members.Select(m => m.Address).Should().BeEquivalentTo(Machines.Take(3));
        full.Members.Should().OnlyContain(m => m.IsHealthy && !m.IsLearner);

        // Assert — a machine the cluster already has cannot be added a second time.
        BareMetalOutcome again = await sut.AddMachineAsync(tenantId, clusterId, Machines[3], BareMetalMachineRole.ControlPlane, null);
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain("already part of this cluster");

        // Act 3 — a healthy control plane is taken out again; it gives up its own seat.
        Guid third;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            third = (await db.BareMetalMachines.SingleAsync(m => m.Address == Machines[2])).Id;
        }

        BareMetalOutcome removed = await sut.RemoveMachineAsync(tenantId, clusterId, third);
        removed.Succeeded.Should().BeTrue(removed.Message);
        removed.Message.Should().Contain("cannot lose", "two control planes tolerate no loss, and the operator is told");

        // Assert — each of the three control-plane changes was preceded by a stored snapshot,
        // and a real one opens again with the cluster's key into something the size of an etcd database.
        store.Objects.Should().HaveCount(3);
        string? snapshotKey = await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, clusterId, TalosClusterService.SnapshotKeyName);
        using MemoryStream opened = new MemoryStream();
        await SnapshotSeal.OpenAsync(new MemoryStream(store.Objects[0].Bytes), opened, Convert.FromBase64String(snapshotKey!));
        opened.Length.Should().BeGreaterThan(100_000);

        // Assert — two seats left, both healthy.
        ControlPlaneView shrunk = await sut.ObserveControlPlaneAsync(tenantId, clusterId);
        shrunk.Members.Select(m => m.Address).Should().BeEquivalentTo(Machines.Take(2));
        shrunk.Members.Should().OnlyContain(m => m.IsHealthy);
    }

    /// <summary>
    /// The restore, on real machines. It needs a fifth and a sixth address, and in
    /// <c>ENTKUBE_TALOS_TEST_KILL</c> a command that destroys the fifth machine, since
    /// losing a control plane is the thing being tested (on the container rig:
    /// <c>docker kill ek-m5</c>).
    /// </summary>
    [Fact]
    public async Task A_lost_control_plane_is_rebuilt_from_a_snapshot_on_another_machine()
    {
        string kill = System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_TEST_KILL") ?? "";

        if (Machines.Length < 6 || kill.Length == 0)
        {
            return;
        }

        // Arrange — a one-control-plane cluster with a stored snapshot.
        Guid tenantId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "restore", Slug = $"restore-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        InMemorySnapshotStore store = new InMemorySnapshotStore();

        TalosClusterService sut = new TalosClusterService(
            testDb.Factory, testDb.CreateVaultService(), TalosProcess.RunAsync, store,
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        BareMetalOutcome created = await sut.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "restore-rig", $"https://{Machines[4]}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: null, FirstMachineAddress: Machines[4], FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;
        (await sut.SetSnapshotDestinationAsync(tenantId, clusterId, Guid.NewGuid())).Succeeded.Should().BeTrue();
        (await sut.TakeSnapshotAsync(tenantId, clusterId)).Should().Match<BareMetalOutcome>(o => o.Succeeded, "a snapshot can be taken from the running cluster");
        Guid snapshotId = (await sut.ListSnapshotsAsync(tenantId, clusterId, take: 1)).Single().Id;

        // Assert — while etcd works, a restore is refused.
        BareMetalOutcome tooEarly = await sut.RestoreAsync(tenantId, clusterId, snapshotId, Machines[5], null);
        tooEarly.Succeeded.Should().BeFalse();
        tooEarly.Message.Should().Contain("still working");

        // Act — the control plane is destroyed, then rebuilt on the sixth machine.
        string[] command = kill.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        using (System.Diagnostics.Process destroyer = System.Diagnostics.Process.Start(command[0], command[1..]))
        {
            await destroyer.WaitForExitAsync();
            destroyer.ExitCode.Should().Be(0, "the rig must be able to destroy the machine");
        }

        BareMetalOutcome restored = await sut.RestoreAsync(tenantId, clusterId, snapshotId, Machines[5], null);

        // Assert — one healthy control plane, at the new address, holding the snapshot's data.
        restored.Succeeded.Should().BeTrue(restored.Message);
        ControlPlaneView view = await sut.ObserveControlPlaneAsync(tenantId, clusterId);
        view.Problem.Should().BeNull();
        view.Members.Should().ContainSingle().Which.Address.Should().Be(Machines[5]);
        view.Members.Single().IsHealthy.Should().BeTrue();
    }
}
