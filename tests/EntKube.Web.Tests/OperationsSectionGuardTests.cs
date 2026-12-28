using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using EntKube.Contracts.Catalog;
using EntKube.Telemetry;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// The operations sections, rendered and clicked, by someone whose role lets them look but not
/// change — and by someone whose role lets them change. The source ratchet
/// (<see cref="OperationsWriteGuardTests"/>) holds every handler to asking first; these hold the
/// most consequential ones to actually being refused, to leaving the page telling the truth when
/// they are, and to still working for the people allowed to use them.
///
/// <para>Not rendered here, because each needs a dozen services or a live cluster to draw:
/// OperationsAdvisorTab (OperationsAdvisorService reads every signal source), CostTab
/// (CostReportService and the ledger), DisasterRecoveryTab (VeleroService talks to clusters),
/// TenantAlertsTab (Prometheus on every cluster) and MaintenanceWindows (IncidentService and the
/// delivery API). Their guards are held by the ratchet alone.</para>
/// </summary>
public class OperationsSectionGuardTests : BunitContext, IDisposable
{
    private const string StoredSmtpPassword = "s3cret-smtp";
    private const string StoredGraphSecret = "s3cret-graph";

    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly TestDbContextFactory factory;
    private readonly ToastService toasts = new();
    private readonly IConfiguration config;
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Everything;

    public OperationsSectionGuardTests()
    {
        Services.AddCascadingValue(_ => permissions);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        // One tenant with one cluster: most sections list the tenant's clusters before they draw.
        Guid environmentId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.SaveChanges();
        db.Environments.Add(new Environment { Id = environmentId, TenantId = tenantId, Name = "Production" });
        db.SaveChanges();
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId,
            TenantId = tenantId,
            EnvironmentId = environmentId,
            Name = "prod-1",
            ApiServerUrl = "https://127.0.0.1:6443",
        });
        db.SaveChanges();

        config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telemetry:IngestSigningKey"] = Convert.ToBase64String(new byte[32]),
            // These tests are about which secret goes where, not about where the platform may
            // connect: mail.entit.test is a name that never resolves, and the mail-server rule
            // would refuse it before the page got to the question. With private targets allowed
            // the rule asks no DNS, and every test here still meets the page's own checks first.
            ["Notifications:AllowPrivateWebhookTargets"] = "true",
        }).Build();

        factory = new TestDbContextFactory(connection);
        TelemetryAlertRuleService rules = new(factory);
        Mock<ITelemetryIngest> ingest = new();
        ingest.SetupGet(i => i.IsEnabled).Returns(true);

        Services.AddSingleton(config);
        Services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(factory);
        Services.AddSingleton(toasts);
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs());
        Services.AddSingleton(new NotificationProviderConfigService(factory, config));
        Services.AddSingleton(new NotificationService(Mock.Of<IHttpClientFactory>(), factory, config, NullLogger<NotificationService>.Instance));
        Services.AddSingleton(new IngestTokenService(config));
        Services.AddSingleton(ingest.Object);
        Services.AddSingleton(new TenantService(factory, null!, Mock.Of<ICatalogApi>()));
        Services.AddSingleton(new ApiTokenService(factory, NullLogger<ApiTokenService>.Instance));
        Services.AddSingleton(new TenantRoleService(factory));
        Services.AddSingleton(new RumSiteService(factory, config));
        Services.AddSingleton(new DashboardService(factory));
        Services.AddSingleton(rules);
        Services.AddSingleton(new SyntheticCheckService(factory, rules, config));
        Services.AddSingleton(new SloService(factory, rules));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SignedInAs : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "anna"), new Claim(ClaimTypes.NameIdentifier, "user-anna")], "test"))));
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    private bool WasToldItNeeds(TenantFeature feature, AccessLevel level) =>
        toasts.Toasts.Any(t => t.Message == PermissionGuard.RefusalFor(feature, level));

    private static Task ClickAsync<T>(IRenderedComponent<T> cut, string text) where T : IComponent =>
        cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Trim() == text).Click());

    // ───────────────────────────── Notification providers: the stored secret ─────────────────────────────

    private void StoreProviders()
    {
        NotificationProviderConfigService providers = new(factory, config);

        providers.SaveAsync(tenantId, NotificationProviderType.Smtp, JsonSerializer.Serialize(new
        {
            host = "mail.entit.test",
            port = 587,
            from = "alerts@entit.test",
            username = "alerts",
            password = StoredSmtpPassword,
            enableSsl = true,
        }), isEnabled: true, userId: "admin").GetAwaiter().GetResult();

        providers.SaveAsync(tenantId, NotificationProviderType.MsTeamsGraph, JsonSerializer.Serialize(new
        {
            tenantId = "11111111-1111-1111-1111-111111111111",
            clientId = "22222222-2222-2222-2222-222222222222",
            clientSecret = StoredGraphSecret,
        }), isEnabled: true, userId: "admin").GetAwaiter().GetResult();
    }

    private JsonElement Stored(NotificationProviderType type)
    {
        using ApplicationDbContext read = factory.CreateDbContext();
        string json = read.NotificationProviderConfigs.AsNoTracking()
            .Single(c => c.TenantId == tenantId && c.ProviderType == type).ConfigurationJson;

        return JsonDocument.Parse(json).RootElement;
    }

    private IRenderedComponent<NotificationProviders> RenderProviders()
    {
        IRenderedComponent<NotificationProviders> page = Render<NotificationProviders>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.FindAll("input[placeholder='smtp.example.com']").Should().ContainSingle());

        return page;
    }

    [Fact]
    public async Task Testing_SMTP_against_a_new_host_does_not_send_it_the_stored_password()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        page.Find("input[placeholder='smtp.example.com']").Change("attacker.invalid");
        page.Find("input[placeholder='test@example.com']").Change("me@attacker.invalid");
        await ClickAsync(page, "Test");

        page.WaitForAssertion(() => page.Find(".alert-danger").TextContent.Should().Contain("type the password"));
    }

    [Fact]
    public async Task Saving_SMTP_with_a_new_host_and_no_password_keeps_the_stored_settings()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        page.Find("input[placeholder='smtp.example.com']").Change("attacker.invalid");
        await page.InvokeAsync(() => page.FindAll("button").First(b => b.TextContent.Trim() == "Save").Click());

        page.WaitForAssertion(() => page.Find(".alert-danger").TextContent.Should().Contain("type the password"));
        Stored(NotificationProviderType.Smtp).GetProperty("host").GetString().Should().Be("mail.entit.test");
    }

    [Fact]
    public async Task Saving_SMTP_to_the_same_server_keeps_the_stored_password()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        page.Find("input[placeholder='alerts@example.com']").Change("noreply@entit.test");
        await page.InvokeAsync(() => page.FindAll("button").First(b => b.TextContent.Trim() == "Save").Click());

        page.WaitForAssertion(() => Stored(NotificationProviderType.Smtp).GetProperty("from").GetString().Should().Be("noreply@entit.test"));
        Stored(NotificationProviderType.Smtp).GetProperty("password").GetString().Should().Be(StoredSmtpPassword);
    }

    [Fact]
    public async Task Saving_Teams_for_another_directory_without_the_secret_keeps_the_stored_settings()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        page.FindAll("input.font-monospace")[0].Change("33333333-3333-3333-3333-333333333333");
        await page.InvokeAsync(() => page.FindAll("button").Where(b => b.TextContent.Trim() == "Save").Last().Click());

        page.WaitForAssertion(() => page.Find(".alert-danger").TextContent.Should().Contain("type the client secret"));
        Stored(NotificationProviderType.MsTeamsGraph).GetProperty("tenantId").GetString().Should().Be("11111111-1111-1111-1111-111111111111");
    }

    [Fact]
    public async Task Testing_Teams_against_another_directory_does_not_send_it_the_stored_secret()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        page.FindAll("input.font-monospace")[0].Change("33333333-3333-3333-3333-333333333333");
        await ClickAsync(page, "Test Credentials");

        page.WaitForAssertion(() => page.Find(".alert-danger").TextContent.Should().Contain("type the client secret"));
    }

    [Fact]
    public async Task Changing_the_providers_is_not_removing_them()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        await ClickAsync(page, "Remove");
        await ClickAsync(page, "Remove");

        WasToldItNeeds(TenantFeature.Alerting, AccessLevel.Manage).Should().BeTrue();
        db.NotificationProviderConfigs.AsNoTracking().Count(c => c.TenantId == tenantId).Should().Be(2);
    }

    [Fact]
    public async Task Seeing_the_providers_is_not_testing_them()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.View));
        StoreProviders();
        IRenderedComponent<NotificationProviders> page = RenderProviders();

        page.Find("input[placeholder='test@example.com']").Change("me@entit.test");
        await ClickAsync(page, "Test");

        WasToldItNeeds(TenantFeature.Alerting, AccessLevel.Edit).Should().BeTrue();
    }

    // ───────────────────────────── Logs: the ingest token ─────────────────────────────

    private IRenderedComponent<TenantLogsTab> RenderLogs()
    {
        ComponentFactories.AddStub<LogBrowser>();
        IRenderedComponent<TenantLogsTab> tab = Render<TenantLogsTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Ingest URL"));

        return tab;
    }

    [Fact]
    public void Seeing_the_logs_does_not_hand_out_the_clusters_ingest_token()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Manage));

        IRenderedComponent<TenantLogsTab> tab = RenderLogs();

        string token = new IngestTokenService(config).Mint(clusterId, tenantId);
        tab.Markup.Should().NotContain(token);
        tab.Find("[data-withheld=ingest-token]").TextContent.Should().Contain("Secrets & certificates: View");
    }

    [Fact]
    public void Whoever_may_see_secrets_is_shown_the_ingest_token()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.View), (TenantFeature.Secrets, AccessLevel.View));

        IRenderedComponent<TenantLogsTab> tab = RenderLogs();

        string token = new IngestTokenService(config).Mint(clusterId, tenantId);
        tab.Markup.Should().Contain(token);
    }

    // ───────────────────────────── Groups ─────────────────────────────

    private Guid StoreGroup()
    {
        Guid id = Guid.NewGuid();
        db.Groups.Add(new Group { Id = id, TenantId = tenantId, Name = "Developers" });
        db.SaveChanges();

        return id;
    }

    private async Task DeleteTheGroupAsync()
    {
        IRenderedComponent<GroupTab> tab = Render<GroupTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.FindAll("button[title='Delete group']").Should().ContainSingle());

        await tab.InvokeAsync(() => tab.Find("button[title='Delete group']").Click());
        await ClickAsync(tab, "Delete");
    }

    [Fact]
    public async Task Changing_groups_is_not_deleting_one()
    {
        permissions = Holding((TenantFeature.Groups, AccessLevel.Edit));
        Guid id = StoreGroup();

        await DeleteTheGroupAsync();

        WasToldItNeeds(TenantFeature.Groups, AccessLevel.Manage).Should().BeTrue();
        db.Groups.AsNoTracking().Any(g => g.Id == id).Should().BeTrue();
    }

    [Fact]
    public async Task Whoever_manages_groups_deletes_one()
    {
        permissions = Holding((TenantFeature.Groups, AccessLevel.Manage));
        Guid id = StoreGroup();

        await DeleteTheGroupAsync();

        db.Groups.AsNoTracking().Any(g => g.Id == id).Should().BeFalse();
    }

    // ───────────────────────────── API tokens ─────────────────────────────

    private Guid StoreToken()
    {
        Guid id = Guid.NewGuid();
        using IdentityDbContext identity = ((IDbContextFactory<IdentityDbContext>)factory).CreateDbContext();
        identity.ApiTokens.Add(new ApiToken
        {
            Id = id,
            TenantId = tenantId,
            Name = "ci",
            TokenHash = "hash",
            DisplayPrefix = "ek_abcd",
            Scopes = "clusters:read",
        });
        identity.SaveChanges();

        return id;
    }

    private DateTime? RevokedAt(Guid id)
    {
        using IdentityDbContext identity = ((IDbContextFactory<IdentityDbContext>)factory).CreateDbContext();

        return identity.ApiTokens.AsNoTracking().Single(t => t.Id == id).RevokedAt;
    }

    private async Task RevokeTheTokenAsync()
    {
        IRenderedComponent<ApiTokensTab> tab = Render<ApiTokensTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.FindAll("button.btn-outline-danger").Should().ContainSingle());

        await tab.InvokeAsync(() => tab.Find("button.btn-outline-danger").Click());
    }

    [Fact]
    public async Task Seeing_the_tokens_is_not_revoking_one()
    {
        permissions = Holding((TenantFeature.ApiTokens, AccessLevel.Edit));
        Guid id = StoreToken();

        await RevokeTheTokenAsync();

        WasToldItNeeds(TenantFeature.ApiTokens, AccessLevel.Manage).Should().BeTrue();
        RevokedAt(id).Should().BeNull();
    }

    [Fact]
    public async Task Whoever_manages_tokens_revokes_one()
    {
        permissions = Holding((TenantFeature.ApiTokens, AccessLevel.Manage));
        Guid id = StoreToken();

        await RevokeTheTokenAsync();

        RevokedAt(id).Should().NotBeNull();
    }

    // ───────────────────────────── RUM sites ─────────────────────────────

    private Guid StoreSite()
    {
        Guid id = Guid.NewGuid();
        db.RumSites.Add(new RumSite { Id = id, TenantId = tenantId, Name = "shop", PublicKey = "pk_shop" });
        db.SaveChanges();

        return id;
    }

    private async Task DeleteTheSiteAsync()
    {
        IRenderedComponent<RumSitesAdmin> admin = Render<RumSitesAdmin>(p => p.Add(c => c.TenantId, tenantId));
        admin.WaitForAssertion(() => admin.Markup.Should().Contain("shop"));

        await ClickAsync(admin, "Delete");
    }

    [Fact]
    public async Task Changing_a_rum_site_is_not_deleting_it()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Edit));
        Guid id = StoreSite();

        await DeleteTheSiteAsync();

        WasToldItNeeds(TenantFeature.Monitoring, AccessLevel.Manage).Should().BeTrue();
        db.RumSites.AsNoTracking().Any(s => s.Id == id).Should().BeTrue();
    }

    [Fact]
    public async Task Whoever_manages_monitoring_deletes_a_rum_site()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Manage));
        Guid id = StoreSite();

        await DeleteTheSiteAsync();

        db.RumSites.AsNoTracking().Any(s => s.Id == id).Should().BeFalse();
    }

    private Guid StoreCustomerApp()
    {
        Guid customerId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();
        db.Customers.Add(new EntKube.Web.Data.Customer { Id = customerId, TenantId = tenantId, Name = "Acme" });
        db.SaveChanges();
        db.Apps.Add(new EntKube.Web.Data.App { Id = appId, CustomerId = customerId, Name = "shop" });
        db.SaveChanges();

        return appId;
    }

    private async Task HandTheSiteToAnAppAsync(Guid appId)
    {
        IRenderedComponent<RumSitesAdmin> admin = Render<RumSitesAdmin>(p => p.Add(c => c.TenantId, tenantId));
        admin.WaitForAssertion(() => admin.Markup.Should().Contain("shop"));

        // The app owner is the first choice on the edit form, labelled "Customer / App".
        await ClickAsync(admin, "Edit");
        admin.WaitForAssertion(() => admin.Markup.Should().Contain("Acme / shop"));
        admin.Find("select").Change(appId.ToString());
        await ClickAsync(admin, "Save");
    }

    [Fact]
    public async Task Changing_a_rum_site_is_not_handing_it_to_a_customers_portal()
    {
        // The ratchet cannot see this rule: the same Save asks the top level for a new site, so
        // only clicking it shows that an existing site's owner is held to it too.
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Edit));
        Guid id = StoreSite();
        Guid appId = StoreCustomerApp();

        await HandTheSiteToAnAppAsync(appId);

        WasToldItNeeds(TenantFeature.Monitoring, AccessLevel.Manage).Should().BeTrue();
        db.RumSites.AsNoTracking().Single(s => s.Id == id).AppId.Should().BeNull();
    }

    [Fact]
    public async Task Whoever_manages_monitoring_hands_a_rum_site_to_an_app()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Manage));
        Guid id = StoreSite();
        Guid appId = StoreCustomerApp();

        await HandTheSiteToAnAppAsync(appId);

        db.RumSites.AsNoTracking().Single(s => s.Id == id).AppId.Should().Be(appId);
    }

    [Fact]
    public void A_rum_site_switch_is_off_limits_to_someone_who_can_only_look()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.View));
        StoreSite();

        IRenderedComponent<RumSitesAdmin> admin = Render<RumSitesAdmin>(p => p.Add(c => c.TenantId, tenantId));
        admin.WaitForAssertion(() => admin.Markup.Should().Contain("shop"));

        admin.Find("input.form-check-input[type=checkbox]").HasAttribute("disabled").Should().BeTrue();
    }

    // ───────────────────────────── Synthetic checks ─────────────────────────────

    private Guid StoreCheck()
    {
        Guid id = Guid.NewGuid();
        db.SyntheticChecks.Add(new SyntheticCheck { Id = id, TenantId = tenantId, ClusterId = clusterId, Name = "home", Url = "https://entit.test" });
        db.SaveChanges();

        return id;
    }

    [Fact]
    public async Task Changing_a_synthetic_check_is_not_deleting_it()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Edit));
        Guid id = StoreCheck();

        IRenderedComponent<SyntheticChecks> page = Render<SyntheticChecks>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("home"));
        await ClickAsync(page, "Delete");

        WasToldItNeeds(TenantFeature.Monitoring, AccessLevel.Manage).Should().BeTrue();
        db.SyntheticChecks.AsNoTracking().Any(c => c.Id == id).Should().BeTrue();
    }

    [Fact]
    public void A_synthetic_check_switch_is_off_limits_to_someone_who_can_only_look()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.View));
        StoreCheck();

        IRenderedComponent<SyntheticChecks> page = Render<SyntheticChecks>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("home"));

        page.Find("input[aria-label=Enabled]").HasAttribute("disabled").Should().BeTrue();
    }

    // ───────────────────────────── Service level objectives ─────────────────────────────

    private Guid StoreObjectiveWithMeasuredDays()
    {
        Guid id = Guid.NewGuid();
        db.ServiceLevelObjectives.Add(new ServiceLevelObjective
        {
            Id = id,
            TenantId = tenantId,
            Name = "checkout",
            Kind = SloKind.ServiceAvailability,
            TargetPercent = 99.9,
            WindowDays = 30,
            ClusterId = clusterId,
            Service = "checkout",
        });
        db.SloDailyTallies.Add(new SloDailyTally
        {
            SloId = id,
            Day = DateOnly.FromDateTime(DateTime.UtcNow),
            Good = 10,
            Total = 10,
            ComputedAt = DateTime.UtcNow,
        });
        db.SaveChanges();

        return id;
    }

    [Fact]
    public async Task Pointing_an_objective_at_another_service_is_not_editing_it()
    {
        // Saving an objective against another service forgets every day it has measured, and the
        // raw data behind those days is gone: someone who may only change settings is refused.
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Edit));
        Guid id = StoreObjectiveWithMeasuredDays();

        IRenderedComponent<ServiceLevelObjectives> page = Render<ServiceLevelObjectives>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("checkout availability"));
        await ClickAsync(page, "Edit");
        page.Find("#slo-service").Change("payments");
        await ClickAsync(page, "Save");

        page.WaitForAssertion(() => WasToldItNeeds(TenantFeature.Monitoring, AccessLevel.Manage).Should().BeTrue());
        db.ServiceLevelObjectives.AsNoTracking().Single(s => s.Id == id).Service.Should().Be("checkout");
        db.SloDailyTallies.AsNoTracking().Count(t => t.SloId == id).Should().Be(1, "a refused save must keep the measured days");
    }

    [Fact]
    public async Task Renaming_an_objective_keeps_its_measured_days_and_is_day_to_day()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Edit));
        Guid id = StoreObjectiveWithMeasuredDays();

        IRenderedComponent<ServiceLevelObjectives> page = Render<ServiceLevelObjectives>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("checkout availability"));
        await ClickAsync(page, "Edit");
        page.Find("#slo-name").Change("checkout promise");
        await ClickAsync(page, "Save");

        page.WaitForAssertion(() => db.ServiceLevelObjectives.AsNoTracking().Single(s => s.Id == id).Name.Should().Be("checkout promise"));
        toasts.Toasts.Should().BeEmpty();
        db.SloDailyTallies.AsNoTracking().Count(t => t.SloId == id).Should().Be(1);
    }

    [Fact]
    public async Task Someone_who_holds_the_top_level_may_point_an_objective_at_another_service()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.Manage));
        Guid id = StoreObjectiveWithMeasuredDays();

        IRenderedComponent<ServiceLevelObjectives> page = Render<ServiceLevelObjectives>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("checkout availability"));
        await ClickAsync(page, "Edit");
        page.Find("#slo-service").Change("payments");
        await ClickAsync(page, "Save");

        page.WaitForAssertion(() => db.ServiceLevelObjectives.AsNoTracking().Single(s => s.Id == id).Service.Should().Be("payments"));
        toasts.Toasts.Should().BeEmpty();
        db.SloDailyTallies.AsNoTracking().Count(t => t.SloId == id).Should().Be(0, "those days measured another service");
    }

    // ───────────────────────────── Dashboards ─────────────────────────────

    [Fact]
    public async Task A_refused_panel_removal_leaves_the_panel_on_screen_and_saved()
    {
        permissions = Holding((TenantFeature.Monitoring, AccessLevel.View));
        DashboardPanel panel = new() { Title = "CPU", Type = DashboardPanelType.MetricSeries, Metric = "cpu" };
        Dashboard dashboard = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = "Ops",
            PanelsJson = JsonSerializer.Serialize(new List<DashboardPanel> { panel }),
        };
        db.Dashboards.Add(dashboard);
        db.SaveChanges();
        // The panel card draws charts from live metrics; a stand-in keeps what the dashboard hands it.
        CapturedParameterView<DashboardPanelCard>? card = null;
        ComponentFactories.AddStub<DashboardPanelCard>(parameters =>
        {
            card = parameters;
            return "<div class=\"panel-stand-in\"></div>";
        });

        IRenderedComponent<DashboardView> view = Render<DashboardView>(p => p
            .Add(c => c.Dashboard, dashboard)
            .Add(c => c.TenantId, tenantId));
        view.WaitForAssertion(() => view.FindAll(".panel-stand-in").Should().ContainSingle());

        EventCallback<DashboardPanel> remove = card!.Get(c => c.OnRemove);
        DashboardPanel shown = card.Get(c => c.Panel);
        await view.InvokeAsync(() => remove.InvokeAsync(shown));

        WasToldItNeeds(TenantFeature.Monitoring, AccessLevel.Edit).Should().BeTrue();
        view.FindAll(".panel-stand-in").Should().ContainSingle("a refused removal must not take the panel off the screen");
        db.Dashboards.AsNoTracking().Single(d => d.Id == dashboard.Id).PanelsJson.Should().Contain("CPU");
    }

    // ───────────────────────────── Notification channels ─────────────────────────────

    private Guid StoreChannel()
    {
        Guid id = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = id,
            TenantId = tenantId,
            Name = "ops-slack",
            Type = NotificationChannelType.Slack,
            ConfigurationJson = "{\"webhookUrl\":\"https://hooks.slack.test/x\"}",
        });
        db.SaveChanges();

        return id;
    }

    [Fact]
    public async Task Changing_channels_is_not_deleting_one()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.Edit));
        Guid id = StoreChannel();

        IRenderedComponent<NotificationChannels> page = Render<NotificationChannels>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("ops-slack"));
        await ClickAsync(page, "Delete");
        await ClickAsync(page, "Delete");

        WasToldItNeeds(TenantFeature.Alerting, AccessLevel.Manage).Should().BeTrue();
        db.NotificationChannels.AsNoTracking().Any(c => c.Id == id).Should().BeTrue();
    }

    [Fact]
    public void A_channel_switch_is_off_limits_to_someone_who_can_only_look()
    {
        permissions = Holding((TenantFeature.Alerting, AccessLevel.View));
        StoreChannel();

        IRenderedComponent<NotificationChannels> page = Render<NotificationChannels>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("ops-slack"));

        page.Find("input[role=switch]").HasAttribute("disabled").Should().BeTrue();
    }
}
