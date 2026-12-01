using AngleSharp.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.Clusters;
using EntKube.Web.Services.ScrapeMonitors;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static EntKube.Web.Tests.ScrapedClusterFake;

namespace EntKube.Web.Tests;

/// <summary>
/// The databases tab, rendered, with the role a person holds handed down the way the tenant page
/// hands it. The registered PostgreSQL part renders without any operator installed, so it is the
/// part these tests drive: taking an instance out of EntKube, dropping a database from its server,
/// and putting a database's password on the screen. The CloudNativePG and MongoDB parts appear only
/// where an operator is installed on a reachable cluster, which a render test cannot stand up; the
/// source ratchet (<see cref="DatabaseWriteGuardTests"/>) holds their handlers.
/// </summary>
public sealed class DatabaseTabGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private const string Password = "hunter2-orders";

    private readonly InterceptingTestDb testDb = new(TestRootKey);
    private readonly VaultService vault;
    private readonly ToastService toasts = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid databaseId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Everything;

    public DatabaseTabGuardRenderTests()
    {
        Services.AddCascadingValue(_ => permissions);

        vault = testDb.CreateVaultService();
        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);
        EntKube.Web.Modules.Api.DeliveryApi delivery = new(testDb.Factory);
        Mock<IKubernetesClientFactory> k8s = new();

        Services.AddSingleton(new DatabaseService(testDb.Factory, TestServices.NoClusterAccess, catalog));
        Services.AddSingleton(new CnpgService(testDb.Factory, vault, TestServices.NoClusterAccess, catalog, delivery, TestServices.NewGate()));
        Services.AddSingleton(new MongoService(testDb.Factory, vault, TestServices.NoClusterAccess, catalog, delivery, TestServices.NewGate()));
        Services.AddSingleton(NewStorageService(k8s.Object, catalog));
        Services.AddSingleton(new RegisteredPostgresService(
            testDb.Factory, vault, TestServices.NoClusterAccess, new StorageBrowserService(null!),
            NullLogger<RegisteredPostgresService>.Instance, delivery));
        Services.AddSingleton<ILogger<DatabaseTab>>(NullLogger<DatabaseTab>.Instance);
        Services.AddSingleton(toasts);
        JSInterop.Mode = JSRuntimeMode.Loose;

        Seed();
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private StorageService NewStorageService(IKubernetesClientFactory k8s, EntKube.Web.Modules.Api.CatalogApi catalog)
    {
        Mock<IHttpClientFactory> http = new();
        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(http.Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        OpenStackS3Service s3 = new(vault, httpFactory, keystone);
        StorageLinkClientFactory clients = new(vault, testDb.Factory, httpFactory, keystone);

        return new StorageService(
            testDb.Factory, vault, s3, keystone, relay, tunnel, agents, k8s,
            new ClusterClientFactory(testDb.Factory, k8s), catalog, clients);
    }

    // A registered PostgreSQL server with one app database, whose password is in the vault.
    private void Seed()
    {
        Guid env = Guid.NewGuid();
        Guid cluster = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Owner", Slug = $"owner-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = env, TenantId = tenantId, Name = "prod" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = cluster, TenantId = tenantId, EnvironmentId = env,
                Name = "prod", ApiServerUrl = "https://k8s.example.com",
            });
            db.Set<RegisteredPostgresInstance>().Add(new RegisteredPostgresInstance
            {
                Id = instanceId, TenantId = tenantId, KubernetesClusterId = cluster,
                Name = "legacy-pg", Namespace = "databases", ServiceName = "legacy-pg",
                AdminPodName = "legacy-pg-0",
            });
            db.Set<RegisteredPostgresDatabase>().Add(new RegisteredPostgresDatabase
            {
                Id = databaseId, RegisteredPostgresInstanceId = instanceId,
                Name = "orders", Owner = "orders_owner", Status = RegisteredPostgresDatabaseStatus.Ready,
            });
            db.SaveChanges();
        }

        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
        vault.SetRegisteredPostgresDatabaseSecretAsync(
            tenantId, databaseId, "PASSWORD", Password, "legacy-pg-orders-credentials", "databases").GetAwaiter().GetResult();
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    private bool InstanceIsStillRegistered()
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.Set<RegisteredPostgresInstance>().AsNoTracking().Any(i => i.Id == instanceId);
    }

    private bool DatabaseIsStillRegistered()
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.Set<RegisteredPostgresDatabase>().AsNoTracking().Any(d => d.Id == databaseId);
    }

    private IRenderedComponent<DatabaseTab> RenderTab()
    {
        IRenderedComponent<DatabaseTab> tab = Render<DatabaseTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("legacy-pg"));
        return tab;
    }

    private static IElement Labelled(IRenderedComponent<DatabaseTab> tab, string label) =>
        tab.FindAll("button").Single(b => b.GetAttribute("aria-label") == label);

    private static IElement Titled(IRenderedComponent<DatabaseTab> tab, string text) =>
        tab.FindAll("button").First(b => b.TextContent.Trim() == text);

    // Opens the instance's card, where its databases and their buttons are.
    private static async Task ExpandInstanceAsync(IRenderedComponent<DatabaseTab> tab)
    {
        await tab.InvokeAsync(() => tab.Find("div.cursor-pointer").Click());
        tab.WaitForAssertion(() => tab.FindAll("button").Should().Contain(b => b.GetAttribute("aria-label") == "Drop database orders"));
    }

    private void TheRefusalNamed(TenantFeature feature, AccessLevel level) =>
        toasts.Toasts.Should().Contain(t => t.Message == PermissionGuard.RefusalFor(feature, level));

    // ───────────────────────────── Taking an instance out of EntKube ─────────────────────────────

    private async Task DeleteTheInstanceAsync()
    {
        IRenderedComponent<DatabaseTab> tab = RenderTab();

        await tab.InvokeAsync(() => Labelled(tab, "Delete registered instance legacy-pg").Click());
        await tab.InvokeAsync(() => Titled(tab, "Delete").Click());
    }

    [Fact]
    public async Task Running_the_databases_is_not_enough_to_delete_a_registered_instance()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.Edit));

        await DeleteTheInstanceAsync();

        InstanceIsStillRegistered().Should().BeTrue();
        TheRefusalNamed(TenantFeature.Databases, AccessLevel.Manage);
    }

    [Fact]
    public async Task Whoever_manages_the_databases_deletes_a_registered_instance()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.Manage));

        await DeleteTheInstanceAsync();

        InstanceIsStillRegistered().Should().BeFalse();
    }

    // ───────────────────────────── Dropping a database from its server ─────────────────────────────

    private async Task RemoveTheDatabaseAsync(string how)
    {
        IRenderedComponent<DatabaseTab> tab = RenderTab();
        await ExpandInstanceAsync(tab);

        await tab.InvokeAsync(() => Labelled(tab, "Drop database orders").Click());
        await tab.InvokeAsync(() => Titled(tab, how).Click());
    }

    /// <summary>
    /// Dropping destroys the data on the server; an editor is refused before anything reaches it,
    /// and the database stays registered.
    /// </summary>
    [Fact]
    public async Task Running_the_databases_is_not_enough_to_drop_one_from_its_server()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.Edit));

        await RemoveTheDatabaseAsync("Drop Database");

        DatabaseIsStillRegistered().Should().BeTrue();
        TheRefusalNamed(TenantFeature.Databases, AccessLevel.Manage);
    }

    /// <summary>Unregistering leaves the data on the server, so an editor may.</summary>
    [Fact]
    public async Task Running_the_databases_is_enough_to_stop_tracking_one()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.Edit));

        await RemoveTheDatabaseAsync("Unregister");

        DatabaseIsStillRegistered().Should().BeFalse();
    }

    [Fact]
    public async Task Seeing_the_databases_is_not_enough_to_stop_tracking_one()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.View));

        await RemoveTheDatabaseAsync("Unregister");

        DatabaseIsStillRegistered().Should().BeTrue();
        TheRefusalNamed(TenantFeature.Databases, AccessLevel.Edit);
    }

    // ───────────────────────────── A database's password on the screen ─────────────────────────────

    private async Task<IRenderedComponent<DatabaseTab>> ViewTheCredentialsAsync()
    {
        IRenderedComponent<DatabaseTab> tab = RenderTab();
        await ExpandInstanceAsync(tab);

        await tab.InvokeAsync(() => Labelled(tab, "View credentials for database orders").Click());
        return tab;
    }

    /// <summary>
    /// Running every database is not the same as reading their passwords: that is Secrets: View,
    /// and without it the password is never read out of the vault.
    /// </summary>
    [Fact]
    public async Task Managing_the_databases_is_not_enough_to_read_a_databases_password()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.Manage));

        IRenderedComponent<DatabaseTab> tab = await ViewTheCredentialsAsync();

        tab.Markup.Should().NotContain(Password);
        TheRefusalNamed(TenantFeature.Secrets, AccessLevel.View);
    }

    [Fact]
    public async Task Whoever_may_see_secrets_reads_a_databases_password()
    {
        permissions = Holding((TenantFeature.Databases, AccessLevel.View), (TenantFeature.Secrets, AccessLevel.View));

        IRenderedComponent<DatabaseTab> tab = await ViewTheCredentialsAsync();

        tab.WaitForAssertion(() => tab.Markup.Should().Contain(Password));
    }
}

/// <summary>
/// The metrics panel under a CNPG cluster. A Kubernetes cluster can be shared by several tenants,
/// so the panel shows — and applies monitors as — the tenant whose page it is on, and nobody
/// else; and applying the monitors is monitoring configuration, which takes Monitoring: Edit.
/// </summary>
public sealed class DatabaseMonitoringPanelGuardTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(TestRootKey);
    private readonly ScrapedClusterFake cluster = new();
    private readonly RecordingMonitors monitors = new();
    private readonly ToastService toasts = new();
    private readonly Guid strangerId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Everything;

    public DatabaseMonitoringPanelGuardTests()
    {
        Services.AddCascadingValue(_ => permissions);
        Services.AddSingleton(cluster.Prometheus);
        Services.AddSingleton<IDbContextFactory<DataServicesDbContext>>(testDb.Factory);
        Services.AddSingleton<IScrapeMonitors>(monitors);
        Services.AddSingleton(toasts);

        cluster.ServeList(PrometheusesPath, ReadsEverything);
        cluster.ServeList(PodMonitorsPath);
        cluster.ServeList(ServiceMonitorsPath);
        cluster.ServeDatabasePods("web", "shop");

        // Two tenants on one Kubernetes cluster: the owner, whose page this is, and a stranger.
        using ApplicationDbContext db = testDb.CreateContext();
        Guid env = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = cluster.TenantId, Name = "Owner", Slug = "owner" });
        db.Tenants.Add(new Tenant { Id = strangerId, Name = "Stranger", Slug = "stranger" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = env, TenantId = cluster.TenantId, Name = "prod" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = cluster.ClusterId, TenantId = cluster.TenantId, EnvironmentId = env,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.AddRange(
            Database(cluster.TenantId, "web", "shop"),
            Database(strangerId, "finance", "ledger"));
        db.SaveChanges();
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private CnpgCluster Database(Guid tenant, string ns, string name) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenant, KubernetesClusterId = cluster.ClusterId,
        Name = name, Namespace = ns, PostgresVersion = "17", StorageSize = "10Gi",
    };

    private IRenderedComponent<DatabaseMonitoringPanel> RenderPanel()
    {
        IRenderedComponent<DatabaseMonitoringPanel> cut = Render<DatabaseMonitoringPanel>(ps => ps
            .Add(p => p.TenantId, cluster.TenantId)
            .Add(p => p.ClusterId, cluster.ClusterId));
        cut.WaitForAssertion(() => cut.FindAll("[data-database='web/shop']").Should().ContainSingle());
        return cut;
    }

    private static void ApplyMonitorsNow(IRenderedComponent<DatabaseMonitoringPanel> cut) =>
        cut.Find("[data-database='web/shop'] [data-apply] button").Click();

    /// <summary>
    /// ⭐ The panel listed every CNPG database on the Kubernetes cluster, whoever's it was: on a
    /// shared cluster the owner saw the stranger's database, its metrics, and a button that applied
    /// monitors as the stranger.
    /// </summary>
    [Fact]
    public void A_shared_cluster_shows_only_the_pages_own_tenants_databases()
    {
        IRenderedComponent<DatabaseMonitoringPanel> cut = RenderPanel();

        cut.FindAll("[data-database]").Should().ContainSingle();
        cut.Markup.Should().NotContain("ledger").And.NotContain("finance");
    }

    [Fact]
    public void Applying_monitors_acts_as_the_pages_tenant()
    {
        IRenderedComponent<DatabaseMonitoringPanel> cut = RenderPanel();

        ApplyMonitorsNow(cut);

        cut.WaitForAssertion(() => monitors.Applied.Should().Equal([(cluster.TenantId, cluster.ClusterId)]));
    }

    /// <summary>
    /// Running the databases is not running monitoring: the button writes ServiceMonitors and
    /// PodMonitors for the whole Kubernetes cluster.
    /// </summary>
    [Fact]
    public void Managing_the_databases_is_not_enough_to_apply_monitors()
    {
        permissions = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Databases] = AccessLevel.Manage,
            [TenantFeature.Monitoring] = AccessLevel.View,
        });
        IRenderedComponent<DatabaseMonitoringPanel> cut = RenderPanel();

        ApplyMonitorsNow(cut);

        monitors.Applied.Should().BeEmpty();
        toasts.Toasts.Should().Contain(t => t.Message == PermissionGuard.RefusalFor(TenantFeature.Monitoring, AccessLevel.Edit));
    }

    [Fact]
    public void Whoever_edits_monitoring_applies_monitors()
    {
        permissions = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Monitoring] = AccessLevel.Edit,
        });
        IRenderedComponent<DatabaseMonitoringPanel> cut = RenderPanel();

        ApplyMonitorsNow(cut);

        cut.WaitForAssertion(() => monitors.Applied.Should().ContainSingle());
    }

    /// <summary>The engine, as the panel sees it: what was asked of it.</summary>
    private sealed class RecordingMonitors : IScrapeMonitors
    {
        public List<(Guid Tenant, Guid Cluster)> Applied { get; } = [];

        public Task<KubernetesOperationResult<ScrapeMonitorPlan>> PlanAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
            Task.FromResult(KubernetesOperationResult<ScrapeMonitorPlan>.Success(new ScrapeMonitorPlan([], [], [])));

        public Task<KubernetesOperationResult<ScrapeMonitorPlan>> ApplyAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default)
        {
            Applied.Add((tenantId, clusterId));
            return PlanAsync(tenantId, clusterId, ct);
        }
    }
}
