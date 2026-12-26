using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's maintenance windows may only ever cover that tenant's own clusters.
///
/// <para>A window names a cluster by id, and that id arrives from a form (and soon from an API
/// caller). <c>CreateMaintenanceWindowAsync</c> stored whatever id it was handed, so a forged
/// value put another tenant's cluster into our window — and the list, which loads the window's
/// cluster to show its name, then handed that stranger's cluster name back to us.</para>
///
/// <para>Each case seeds a cluster for both tenants, so an empty or refused answer is a refusal
/// and not an absence.</para>
/// </summary>
public class MaintenanceWindowTenancyTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly IncidentService sut;

    private readonly Guid ourTenant = Guid.NewGuid();
    private readonly Guid theirTenant = Guid.NewGuid();
    private readonly Guid ourCluster;
    private readonly Guid theirCluster;

    public MaintenanceWindowTenancyTests()
    {
        // Two tenants, one cluster each, in a real (in-memory) database so the queries run as
        // they do in production.
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        TestDbContextFactory factory = new(connection);
        sut = new IncidentService(factory, new EntKube.Web.Modules.Api.DeliveryApi(factory));

        ourCluster = Seed(ourTenant, "ours");
        theirCluster = Seed(theirTenant, "theirs");
        db.SaveChanges();
    }

    private Guid Seed(Guid tenantId, string slug)
    {
        Guid envId = Guid.NewGuid();
        Guid clusterId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = slug, Slug = slug });
        db.Environments.Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "prod" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId,
            TenantId = tenantId,
            EnvironmentId = envId,
            Name = $"{slug}-1",
            ApiServerUrl = $"https://{slug}.example",
        });
        return clusterId;
    }

    private Task CreateAsync(Guid tenantId, Guid? clusterId, string title)
    {
        return sut.CreateMaintenanceWindowAsync(
            tenantId, title, null, clusterId,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2), "someone");
    }

    [Fact]
    public async Task CreateMaintenanceWindowAsync_OnAnotherTenantsCluster_IsRefusedAndNothingIsStored()
    {
        // We forge their cluster's id into our own window.
        Func<Task> act = () => CreateAsync(ourTenant, theirCluster, "forged");

        // The service says no, in words the page can show the operator...
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*cluster*not*this tenant*");

        // ...and refuses before anything is written: no window exists anywhere.
        db.ChangeTracker.Clear();
        (await db.MaintenanceWindows.CountAsync()).Should().Be(0,
            "the refusal must come before the write, not after it");
    }

    [Fact]
    public async Task GetMaintenanceWindowsAsync_NeverNamesAnotherTenantsCluster()
    {
        // A window pointing at their cluster may already be on file in our name — stored before
        // creating learned to refuse. We put one there directly, next to one of our own.
        db.MaintenanceWindows.Add(new MaintenanceWindow
        {
            TenantId = ourTenant, ClusterId = theirCluster, Title = "legacy-forged",
            StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(1), CreatedBy = "someone",
        });
        await db.SaveChangesAsync();
        await CreateAsync(ourTenant, ourCluster, "ours");

        List<MaintenanceWindow> windows = await sut.GetMaintenanceWindowsAsync(ourTenant);

        // Our own window is listed with our cluster's name — so the list does load clusters...
        windows.Should().Contain(w => w.Title == "ours" && w.Cluster != null && w.Cluster.Name == "ours-1");

        // ...and none of what it hands back carries their cluster, by id or by name.
        windows.Should().NotContain(w => w.ClusterId == theirCluster);
        windows.Select(w => w.Cluster?.Name).Should().NotContain("theirs-1");
    }

    [Fact]
    public async Task GetUpcomingMaintenanceAsync_NeverNamesAnotherTenantsCluster()
    {
        // The customer maintenance notice and the monitoring overview read the coming week's
        // windows the same way the list does, cluster and all. A forged window already on file
        // in our name must not carry their cluster's name onto those pages either.
        db.MaintenanceWindows.Add(new MaintenanceWindow
        {
            TenantId = ourTenant, ClusterId = theirCluster, Title = "legacy-forged",
            StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(1), CreatedBy = "someone",
        });
        await db.SaveChangesAsync();
        await CreateAsync(ourTenant, ourCluster, "ours");

        List<MaintenanceWindow> upcoming = await sut.GetUpcomingMaintenanceAsync(ourTenant);

        // Our own window is there with our cluster's name, so the read does load clusters...
        upcoming.Should().Contain(w => w.Title == "ours" && w.Cluster != null && w.Cluster.Name == "ours-1");

        // ...and nothing it hands back carries their cluster, by id or by name.
        upcoming.Should().NotContain(w => w.ClusterId == theirCluster);
        upcoming.Select(w => w.Cluster?.Name).Should().NotContain("theirs-1");
    }

    [Fact]
    public async Task DeleteMaintenanceWindowAsync_ByAStranger_LeavesOurWindowInPlace()
    {
        await CreateAsync(ourTenant, ourCluster, "ours");
        Guid ourWindow = db.MaintenanceWindows.AsNoTracking().Single().Id;

        // They know our window's id and ask to delete it in their own name.
        await sut.DeleteMaintenanceWindowAsync(theirTenant, ourWindow);

        db.ChangeTracker.Clear();
        (await db.MaintenanceWindows.AnyAsync(w => w.Id == ourWindow)).Should().BeTrue(
            "the window exists, so keeping it is a refusal and not an absence");

        // We still can.
        await sut.DeleteMaintenanceWindowAsync(ourTenant, ourWindow);
        db.ChangeTracker.Clear();
        (await db.MaintenanceWindows.AnyAsync(w => w.Id == ourWindow)).Should().BeFalse();
    }

    [Fact]
    public async Task CreateMaintenanceWindowAsync_OnOurOwnClusterOrAllClusters_StillWorks()
    {
        await CreateAsync(ourTenant, ourCluster, "one cluster");
        await CreateAsync(ourTenant, null, "every cluster");

        List<MaintenanceWindow> windows = await sut.GetMaintenanceWindowsAsync(ourTenant);

        windows.Should().HaveCount(2);
        windows.Should().Contain(w => w.Title == "one cluster" && w.ClusterId == ourCluster);
        windows.Should().Contain(w => w.Title == "every cluster" && w.ClusterId == null);
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }
}
