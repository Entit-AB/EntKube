using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// Installing the essentials on a cluster that runs on its own machines: the choice is checked
/// against the cluster as it is, written down as a blueprint, and handed to the bootstrap runner.
/// </summary>
public sealed class BareMetalEssentialsInstallerTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();

    private static readonly BareMetalEssentials Usual = new(
        AddressRange: "10.0.0.200-10.0.0.210",
        Storage: BareMetalStorage.LocalVolumes,
        IngressAndTls: true,
        Observability: false,
        SelfHealing: false);

    public BareMetalEssentialsInstallerTests()
    {
        using ApplicationDbContext db = testDb.CreateContext();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "rack", Slug = $"rack-{tenantId:N}" });
        db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        testDb.Dispose();
    }

    private BareMetalEssentialsInstaller Build() =>
        new BareMetalEssentialsInstaller(testDb.Factory, new ClusterBlueprintService(testDb.Factory));

    /// <summary>A cluster with one control plane, and a worker unless the test is about not having one.</summary>
    private async Task<Guid> ACluster(
        bool withWorker = true, bool workloadsOnControlPlanes = false,
        BareMetalBase @base = BareMetalBase.Talos, string? installImage = null, Guid? owner = null,
        string? serviceAddresses = null, BareMetalStorage volumes = BareMetalStorage.None)
    {
        Guid clusterId = Guid.NewGuid();
        Guid ownerId = owner ?? tenantId;

        using ApplicationDbContext db = testDb.CreateContext();

        if (ownerId != tenantId)
        {
            db.Tenants.Add(new Tenant { Id = ownerId, Name = "other", Slug = $"other-{ownerId:N}" });
            db.Environments.Add(new Data.Environment { Id = Guid.NewGuid(), TenantId = ownerId, Name = "production" });
            await db.SaveChangesAsync();
        }

        Guid environment = await db.Environments.Where(e => e.TenantId == ownerId).Select(e => e.Id).FirstAsync();

        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = ownerId, EnvironmentId = environment,
            Name = "rack-one", ApiServerUrl = "https://10.0.0.10:6443"
        });

        List<BareMetalMachine> machines =
        [
            new BareMetalMachine
            {
                Id = Guid.NewGuid(), Address = "10.0.0.21", Role = BareMetalMachineRole.ControlPlane,
                State = BareMetalMachineState.Member
            }
        ];

        if (withWorker)
        {
            machines.Add(new BareMetalMachine
            {
                Id = Guid.NewGuid(), Address = "10.0.0.31", Role = BareMetalMachineRole.Worker,
                State = BareMetalMachineState.Member
            });
        }

        db.BareMetalClusters.Add(new BareMetalCluster
        {
            Id = Guid.NewGuid(), TenantId = ownerId, ClusterId = clusterId, Base = @base,
            Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.1",
            WorkloadsOnControlPlanes = workloadsOnControlPlanes, InstallImage = installImage,
            ServiceAddresses = serviceAddresses, Volumes = volumes,
            Machines = machines
        });

        await db.SaveChangesAsync();
        return clusterId;
    }

    private async Task<List<BootstrapStepRun>> QueuedSteps(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();

        BootstrapRun run = await db.BootstrapRuns.SingleAsync(r => r.ClusterId == clusterId);
        return await db.BootstrapStepRuns.Where(s => s.BootstrapRunId == run.Id).OrderBy(s => s.Order).ToListAsync();
    }

    [Fact]
    public async Task A_sound_choice_queues_a_run_with_the_components_in_order()
    {
        Guid clusterId = await ACluster();

        BareMetalOutcome outcome = await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        outcome.Succeeded.Should().BeTrue(outcome.Message);

        List<BootstrapStepRun> steps = await QueuedSteps(clusterId);
        steps.Select(s => s.Key).Should().Equal(
            "metallb", "metallb-address-pool", "local-path-provisioner", "cert-manager", "traefik");
        steps.Single(s => s.Key == "metallb-address-pool").ResolvedParametersJson.Should().Contain("10.0.0.200-10.0.0.210");
        steps.Should().OnlyContain(s => s.Status == BootstrapStepStatus.Pending);
    }

    [Fact]
    public async Task The_choice_is_kept_as_a_blueprint_named_after_the_cluster()
    {
        // An ordinary blueprint, so what was installed can be read, changed and applied again
        // from the same place as any other.
        Guid clusterId = await ACluster();

        await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        using ApplicationDbContext db = testDb.CreateContext();
        ClusterBlueprint blueprint = await db.ClusterBlueprints.Include(b => b.Steps).SingleAsync();
        blueprint.Name.Should().Be("rack-one-essentials");
        blueprint.TenantId.Should().Be(tenantId);
        blueprint.Steps.Should().HaveCount(5);
    }

    [Fact]
    public async Task A_range_that_includes_one_of_the_clusters_own_machines_is_refused_and_nothing_is_queued()
    {
        Guid clusterId = await ACluster();

        BareMetalOutcome outcome = await Build().InstallAsync(
            tenantId, clusterId, Usual with { AddressRange = "10.0.0.20-10.0.0.40" }, "anna");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.21");

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BootstrapRuns.CountAsync()).Should().Be(0);
        (await db.ClusterBlueprints.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_range_that_includes_the_api_address_is_refused()
    {
        Guid clusterId = await ACluster();

        BareMetalOutcome outcome = await Build().InstallAsync(
            tenantId, clusterId, Usual with { AddressRange = "10.0.0.8/29" }, "anna");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.10");
    }

    [Fact]
    public async Task A_cluster_with_nowhere_to_run_workloads_is_refused()
    {
        // Control planes carry a taint that keeps ordinary pods off them. With no worker, every
        // component would sit Pending until its install timed out.
        Guid clusterId = await ACluster(withWorker: false);

        BareMetalOutcome outcome = await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("worker");

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BootstrapRuns.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_cluster_whose_control_planes_run_workloads_needs_no_worker_and_announces_from_them()
    {
        Guid clusterId = await ACluster(withWorker: false, workloadsOnControlPlanes: true);

        BareMetalOutcome outcome = await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        (await QueuedSteps(clusterId)).Single(s => s.Key == "metallb")
            .ResolvedParametersJson.Should().Contain("\"announce-from-control-planes\":\"true\"");
    }

    [Fact]
    public async Task Replicated_volumes_on_talos_with_the_stock_image_are_refused()
    {
        // Longhorn needs iSCSI on the machine. Talos gets it only from an install image built
        // with the extension; with the stock image every volume would fail to attach.
        Guid clusterId = await ACluster();

        BareMetalOutcome outcome = await Build().InstallAsync(
            tenantId, clusterId, Usual with { Storage = BareMetalStorage.Replicated }, "anna");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("iscsi-tools");
    }

    [Fact]
    public async Task Replicated_volumes_on_talos_with_an_image_the_operator_built_are_accepted()
    {
        Guid clusterId = await ACluster(installImage: "factory.talos.dev/metal-installer/abc123:v1.14.7");

        BareMetalOutcome outcome = await Build().InstallAsync(
            tenantId, clusterId, Usual with { Storage = BareMetalStorage.Replicated }, "anna");

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        (await QueuedSteps(clusterId)).Select(s => s.Key).Should().Contain("longhorn");
    }

    [Fact]
    public async Task Installing_again_with_another_choice_replaces_the_blueprints_steps()
    {
        Guid clusterId = await ACluster();
        await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        // The first run is over before anyone asks again.
        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BootstrapRun first = await db.BootstrapRuns.SingleAsync();
            first.Status = BootstrapRunStatus.Succeeded;
            await db.SaveChangesAsync();
        }

        BareMetalOutcome again = await Build().InstallAsync(
            tenantId, clusterId, Usual with { IngressAndTls = false, SelfHealing = true }, "anna");

        again.Succeeded.Should().BeTrue(again.Message);

        using ApplicationDbContext check = testDb.CreateContext();
        ClusterBlueprint blueprint = await check.ClusterBlueprints.Include(b => b.Steps).SingleAsync();
        blueprint.Steps.OrderBy(s => s.Order).Select(s => s.Key).Should().Equal(
            "metallb", "metallb-address-pool", "local-path-provisioner", "entkube-selfheal");
    }

    [Fact]
    public async Task While_a_run_is_already_going_a_second_one_is_refused_in_words()
    {
        Guid clusterId = await ACluster();
        await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        BareMetalOutcome second = await Build().InstallAsync(tenantId, clusterId, Usual, "anna");

        second.Succeeded.Should().BeFalse();
        second.Message.Should().Contain("already in progress");
    }

    [Fact]
    public async Task Another_tenants_cluster_is_not_found()
    {
        Guid theirs = await ACluster(owner: Guid.NewGuid());

        BareMetalOutcome outcome = await Build().InstallAsync(tenantId, theirs, Usual, "anna");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not found");

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BootstrapRuns.CountAsync()).Should().Be(0);
    }

    // ──────── What was chosen when the cluster was created, installed without being asked ────────

    private async Task<DateTime?> EssentialsStartedAt(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).EssentialsStartedAt;
    }

    [Fact]
    public async Task What_was_planned_is_installed_once_the_cluster_can_run_workloads()
    {
        // Arrange — the operator gave addresses and chose local volumes when creating the cluster.
        Guid clusterId = await ACluster(serviceAddresses: "10.0.0.200-10.0.0.210", volumes: BareMetalStorage.LocalVolumes);

        // Act
        BareMetalOutcome? outcome = await Build().InstallPlannedAsync(tenantId, clusterId);

        // Assert — the load balancer and the volumes, and nothing nobody asked for.
        outcome.Should().NotBeNull();
        outcome!.Succeeded.Should().BeTrue(outcome.Message);
        (await QueuedSteps(clusterId)).Select(s => s.Key).Should().Equal("metallb", "metallb-address-pool", "local-path-provisioner");
        (await EssentialsStartedAt(clusterId)).Should().NotBeNull();
    }

    [Fact]
    public async Task What_was_planned_waits_while_nothing_in_the_cluster_can_run_workloads()
    {
        // Arrange — one control plane that keeps ordinary pods off, and no worker yet.
        Guid clusterId = await ACluster(withWorker: false, serviceAddresses: "10.0.0.200-10.0.0.210", volumes: BareMetalStorage.LocalVolumes);

        // Act
        BareMetalOutcome? outcome = await Build().InstallPlannedAsync(tenantId, clusterId);

        // Assert — not a refusal and not a failure: it is simply not time yet.
        outcome.Should().BeNull();
        (await EssentialsStartedAt(clusterId)).Should().BeNull();

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BootstrapRuns.AnyAsync(r => r.ClusterId == clusterId)).Should().BeFalse();
    }

    [Fact]
    public async Task What_was_planned_is_installed_only_once()
    {
        // Arrange
        Guid clusterId = await ACluster(serviceAddresses: "10.0.0.200-10.0.0.210", volumes: BareMetalStorage.LocalVolumes);
        await Build().InstallPlannedAsync(tenantId, clusterId);

        // Act — a second machine joins later.
        BareMetalOutcome? again = await Build().InstallPlannedAsync(tenantId, clusterId);

        // Assert — from here on the operator changes these like any other component.
        again.Should().BeNull();

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BootstrapRuns.CountAsync(r => r.ClusterId == clusterId)).Should().Be(1);
    }

    [Fact]
    public async Task A_cluster_with_nothing_planned_is_left_alone()
    {
        Guid clusterId = await ACluster();

        (await Build().InstallPlannedAsync(tenantId, clusterId)).Should().BeNull();

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.BootstrapRuns.AnyAsync(r => r.ClusterId == clusterId)).Should().BeFalse();
    }

    [Fact]
    public async Task What_was_planned_and_could_not_start_is_tried_again_the_next_time()
    {
        // Arrange — the addresses now include a machine that joined after the plan was made.
        Guid clusterId = await ACluster(serviceAddresses: "10.0.0.30-10.0.0.40", volumes: BareMetalStorage.LocalVolumes);

        // Act
        BareMetalOutcome? outcome = await Build().InstallPlannedAsync(tenantId, clusterId);

        // Assert — the operator is told why, and nothing is marked as done.
        outcome.Should().NotBeNull();
        outcome!.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("10.0.0.31");
        (await EssentialsStartedAt(clusterId)).Should().BeNull();
    }

    [Fact]
    public async Task What_another_tenant_planned_is_not_installed_for_this_one()
    {
        Guid clusterId = await ACluster(owner: Guid.NewGuid(), serviceAddresses: "10.0.0.200-10.0.0.210", volumes: BareMetalStorage.LocalVolumes);

        (await Build().InstallPlannedAsync(tenantId, clusterId)).Should().BeNull();
        (await EssentialsStartedAt(clusterId)).Should().BeNull();
    }

    [Fact]
    public async Task On_Talos_replicated_volumes_are_kept_in_the_directory_the_machines_were_given()
    {
        // Arrange — a Talos cluster created for replicated volumes: its machines were installed
        // with one directory the kubelet can see.
        Guid clusterId = await ACluster(
            installImage: BareMetalPlan.TalosImageForReplicatedVolumes, volumes: BareMetalStorage.Replicated);

        // Act
        BareMetalOutcome? outcome = await Build().InstallPlannedAsync(tenantId, clusterId);

        // Assert
        outcome!.Succeeded.Should().BeTrue(outcome.Message);
        BootstrapStepRun longhorn = (await QueuedSteps(clusterId)).Single(s => s.Key == "longhorn");
        longhorn.ResolvedParametersJson.Should().Contain(TalosCommands.ReplicatedVolumesDirectory);
    }

    [Fact]
    public async Task On_kubeadm_replicated_volumes_keep_the_drivers_own_directory()
    {
        Guid clusterId = await ACluster(@base: BareMetalBase.Kubeadm, volumes: BareMetalStorage.Replicated);

        BareMetalOutcome? outcome = await Build().InstallPlannedAsync(tenantId, clusterId);

        outcome!.Succeeded.Should().BeTrue(outcome.Message);
        BootstrapStepRun longhorn = (await QueuedSteps(clusterId)).Single(s => s.Key == "longhorn");
        longhorn.ResolvedParametersJson.Should().NotContain("data-path");
    }
}
