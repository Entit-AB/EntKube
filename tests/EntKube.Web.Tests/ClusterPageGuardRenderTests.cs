using System.Text.Json.Nodes;
using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.ScrapeMonitors;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The cluster page's most consequential writes, clicked for real by someone whose role is one
/// step short. <see cref="ClusterPageWriteGuardTests"/> reads the source and holds every handler to
/// asking first; these render the parts that can be rendered with a database and a mock or two,
/// press the button, and look at what was (not) written.
///
/// <para>Not rendered here, and why: <c>ClusterDetail</c> injects some twenty services (Helm, the
/// vault, Keycloak, Harbor, every telemetry backend…); <c>HeadscaleVpnTab</c>, <c>NetworkingTab</c>,
/// <c>ClusterNodes</c>, <c>CaTrustTab</c>, <c>TenantKyvernoPoliciesTab</c> and <c>AlertPanel</c> each
/// reach a live cluster through a concrete service before they show anything worth pressing. Their
/// guards are held by the source ratchet.</para>
/// </summary>
public sealed class ClusterPageGuardRenderTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory dbFactory;
    private readonly ToastService toasts = new();
    private readonly Mock<IScrapeMonitors> monitors = new(MockBehavior.Strict);

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Everything;

    public ClusterPageGuardRenderTests()
    {
        Services.AddCascadingValue(_ => permissions);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        dbFactory = new TestDbContextFactory(connection);

        using (ApplicationDbContext db = dbFactory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "prod" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
                Name = "prod-1", ApiServerUrl = "https://api.example.com",
            });
            db.SaveChanges();
        }

        Services.AddSingleton(toasts);
        Services.AddSingleton(new MtlsService(dbFactory, NullLogger<MtlsService>.Instance));
        Services.AddSingleton(new ClusterBlueprintService(dbFactory));
        Services.AddSingleton(monitors.Object);
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static EffectivePermissions Holding(TenantFeature feature, AccessLevel level) =>
        EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel> { [feature] = level });

    private string LastToast() => toasts.Toasts.LastOrDefault()?.Message ?? "";

    // ───────────────────────────── Client CA trust anchors (Governance) ─────────────────────────────

    private async Task<Guid> AnAnchorAsync()
    {
        MtlsService mtls = Services.GetRequiredService<MtlsService>();
        ClientCaBundle anchor = await mtls.CreateBundleAsync(tenantId, "partners", "Partner CAs", 8443);
        return anchor.Id;
    }

    private async Task DeleteTheAnchorAsync()
    {
        IRenderedComponent<ClientCaTrustPanel> panel = Render<ClientCaTrustPanel>(p => p.Add(c => c.TenantId, tenantId));
        panel.WaitForAssertion(() => panel.FindAll("button .bi-trash").Should().NotBeEmpty());

        await panel.InvokeAsync(() => panel.FindAll("button").First(b => b.QuerySelector(".bi-trash") is not null).Click());
    }

    private bool AnchorExists(Guid id)
    {
        using ConnectivityDbContext db = ((IDbContextFactory<ConnectivityDbContext>)dbFactory).CreateDbContext();
        return db.ClientCaBundles.AsNoTracking().Any(b => b.Id == id);
    }

    [Fact]
    public async Task Configuring_trust_anchors_is_not_enough_to_remove_one()
    {
        Guid anchor = await AnAnchorAsync();
        permissions = Holding(TenantFeature.Governance, AccessLevel.Edit);

        await DeleteTheAnchorAsync();

        AnchorExists(anchor).Should().BeTrue("every route relying on the anchor would lose client authentication");
        LastToast().Should().Contain("Manage");
    }

    [Fact]
    public async Task Whoever_runs_governance_removes_an_anchor()
    {
        Guid anchor = await AnAnchorAsync();
        permissions = Holding(TenantFeature.Governance, AccessLevel.Manage);

        await DeleteTheAnchorAsync();

        AnchorExists(anchor).Should().BeFalse();
    }

    [Fact]
    public async Task Running_the_cluster_is_not_enough_to_change_the_tenants_client_trust()
    {
        // The anchors are shown on every cluster's CA trust tab, but they are the tenant's: a
        // Clusters: Manage holder without Governance cannot remove one.
        Guid anchor = await AnAnchorAsync();
        permissions = Holding(TenantFeature.Clusters, AccessLevel.Manage);

        await DeleteTheAnchorAsync();

        AnchorExists(anchor).Should().BeTrue();
    }

    // ───────────────────────────── Bootstrap from a blueprint (Clusters) ─────────────────────────────

    private async Task<ClusterBlueprint> ABlueprintWithAPasswordAsync()
    {
        ClusterBlueprintService blueprints = Services.GetRequiredService<ClusterBlueprintService>();
        ClusterBlueprint blueprint = await blueprints.CreateBlueprintAsync(tenantId, "Platform", null);
        await blueprints.AddStepAsync(
            tenantId, blueprint.Id, BlueprintStepType.Component, "keycloak", "Keycloak", "keycloak",
            new Dictionary<string, string> { ["admin-password"] = "s3cret-bootstrap-pw" });
        return blueprint;
    }

    private List<BootstrapRun> Runs()
    {
        using FleetDbContext db = ((IDbContextFactory<FleetDbContext>)dbFactory).CreateDbContext();
        return [.. db.BootstrapRuns.AsNoTracking().Where(r => r.ClusterId == clusterId)];
    }

    private IRenderedComponent<ClusterBootstrapPanel> BootstrapPanel() =>
        Render<ClusterBootstrapPanel>(p => p.Add(c => c.TenantId, tenantId).Add(c => c.ClusterId, clusterId));

    [Fact]
    public async Task Running_the_cluster_is_not_enough_to_review_a_bootstrap_and_its_passwords()
    {
        ClusterBlueprint blueprint = await ABlueprintWithAPasswordAsync();
        permissions = Holding(TenantFeature.Clusters, AccessLevel.Edit);

        IRenderedComponent<ClusterBootstrapPanel> panel = BootstrapPanel();

        // The launch card is not offered: there is no blueprint to pick, so no review to load.
        panel.FindAll("select").Should().BeEmpty();
        panel.Markup.Should().NotContain("s3cret-bootstrap-pw");
        Runs().Should().BeEmpty();
        blueprint.Should().NotBeNull();
    }

    [Fact]
    public async Task Whoever_may_install_onto_the_cluster_reviews_and_starts_a_bootstrap()
    {
        ClusterBlueprint blueprint = await ABlueprintWithAPasswordAsync();
        permissions = Holding(TenantFeature.Clusters, AccessLevel.Manage);

        IRenderedComponent<ClusterBootstrapPanel> panel = BootstrapPanel();
        await panel.InvokeAsync(() => panel.Find("select").Change(blueprint.Id.ToString()));
        panel.WaitForAssertion(() => panel.FindAll("button").Should().Contain(b => b.TextContent.Contains("Start bootstrap")));

        await panel.InvokeAsync(() => panel.FindAll("button").First(b => b.TextContent.Contains("Start bootstrap")).Click());

        Runs().Should().ContainSingle();
    }

    [Fact]
    public async Task Seeing_the_cluster_is_not_enough_to_cancel_its_bootstrap()
    {
        ClusterBlueprint blueprint = await ABlueprintWithAPasswordAsync();
        BootstrapRun run = await Services.GetRequiredService<ClusterBlueprintService>()
            .StartBootstrapAsync(tenantId, clusterId, blueprint.Id, null, triggeredBy: null);
        permissions = Holding(TenantFeature.Clusters, AccessLevel.View);

        IRenderedComponent<ClusterBootstrapPanel> panel = BootstrapPanel();
        panel.WaitForAssertion(() => panel.FindAll("button").Should().Contain(b => b.TextContent.Contains("Cancel")));
        await panel.InvokeAsync(() => panel.FindAll("button").First(b => b.TextContent.Contains("Cancel")).Click());

        Runs().Single(r => r.Id == run.Id).Status.Should().Be(BootstrapRunStatus.Queued, "a cancel halts an install midway");
        LastToast().Should().Contain("Edit");
    }

    // ───────────────────────────── Scrape monitors (Monitoring) ─────────────────────────────

    private void APlanWithAChange()
    {
        MonitorIdentity pod = new(MonitorKind.PodMonitor, "shop", "entkube-orders");
        ScrapeMonitorPlan plan = new(
            [new MonitorPlanRow("orders", "Orders", "Database", "shop", pod, MonitorState.Managed, MonitorChange.Create,
                "The orders database.", [], null, null)],
            [new PlannedMonitor(pod, new JsonObject(), MonitorChange.Create)],
            []);
        monitors.Setup(m => m.PlanAsync(tenantId, clusterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(KubernetesOperationResult<ScrapeMonitorPlan>.Success(plan));
    }

    private async Task PressApplyAsync()
    {
        IRenderedComponent<ScrapeMonitorsPanel> panel = Render<ScrapeMonitorsPanel>(p => p
            .Add(c => c.TenantId, tenantId).Add(c => c.ClusterId, clusterId));
        panel.WaitForAssertion(() => panel.FindAll("button").Should().Contain(b => b.TextContent.Contains("Apply monitors now")));

        await panel.InvokeAsync(() => panel.FindAll("button").First(b => b.TextContent.Contains("Apply monitors now")).Click());
    }

    [Fact]
    public async Task Seeing_the_monitors_is_not_enough_to_rewrite_them()
    {
        APlanWithAChange();
        permissions = Holding(TenantFeature.Monitoring, AccessLevel.View);

        await PressApplyAsync();

        monitors.Verify(m => m.ApplyAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        LastToast().Should().Contain("Edit");
    }

    [Fact]
    public async Task Running_the_cluster_is_not_enough_to_rewrite_its_monitors()
    {
        // The panel sits on the cluster page, but monitoring configuration is Monitoring's.
        APlanWithAChange();
        permissions = Holding(TenantFeature.Clusters, AccessLevel.Manage);

        await PressApplyAsync();

        monitors.Verify(m => m.ApplyAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Whoever_configures_monitoring_applies_them()
    {
        APlanWithAChange();
        monitors.Setup(m => m.ApplyAsync(tenantId, clusterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(KubernetesOperationResult<ScrapeMonitorPlan>.Success(new ScrapeMonitorPlan([], [], [])));
        permissions = Holding(TenantFeature.Monitoring, AccessLevel.Edit);

        await PressApplyAsync();

        monitors.Verify(m => m.ApplyAsync(tenantId, clusterId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
