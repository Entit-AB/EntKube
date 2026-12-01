using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AngleSharp.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The platform pages as a person uses them: the most consequential writes, clicked.
///
/// <para>Most of these are a page left open while someone's role was lowered. The page was drawn
/// for a role that could delete — the confirm button is on the screen — and by the time it is
/// pressed the role no longer can. Hiding a button cannot help there: the button is already
/// showing. Only the handler asking again does, which is what these show, each beside the
/// positive control that proves the same click does write when the role allows it.</para>
///
/// <para>Not rendered here, and why: the vault tab takes seven data services (tenants, storage,
/// CNPG, MongoDB, registered Postgres, app governance, the vault), the new-cluster wizard ends in
/// a forced navigation, and the secret-expiry tab's writes sit behind buttons that are disabled or
/// hidden below their level, so a stale click cannot reach them. The ratchet in
/// <see cref="PlatformWriteGuardTests"/> holds every one of their handlers to its guard.</para>
/// </summary>
public class PlatformWriteGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly VaultService vault;
    private readonly ClusterBlueprintService blueprints;
    private readonly ToastService toasts = new();

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();

    // The tenant page hands its permissions down as a cascading value that can change while the
    // page is open — which is exactly the case the handlers have to survive.
    private readonly CascadingValueSource<EffectivePermissions> permissions = new(EffectivePermissions.Everything, isFixed: false);

    public PlatformWriteGuardRenderTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddCascadingValue<EffectivePermissions>(_ => permissions);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        using (ApplicationDbContext db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
            db.SaveChanges();
        }

        factory = new TestDbContextFactory(connection);
        vault = new VaultService(factory, new VaultEncryptionService(TestRootKey), TestServices.NoClusterAccess);
        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
        blueprints = new ClusterBlueprintService(factory);

        Mock<IKubernetesClientFactory> k8s = new();
        Mock<IHttpClientFactory> innerHttp = new();
        innerHttp.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        AgentRegistry agents = new(factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(innerHttp.Object, agents);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, factory);
        EntKube.Web.Modules.Api.CatalogApi catalog = new(factory);

        Services.AddSingleton(vault);
        Services.AddSingleton(blueprints);
        Services.AddSingleton(new TenantService(factory, vault, catalog));
        Services.AddSingleton(new StorageService(
            factory, vault, new OpenStackS3Service(vault, httpFactory, keystone),
            keystone, new ClusterEgressRelay(NullLogger<ClusterEgressRelay>.Instance), tunnel, agents, k8s.Object,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(factory, k8s.Object),
            catalog,
            new StorageLinkClientFactory(vault, factory, httpFactory, keystone)));
        Services.AddSingleton(new CertificateDistributionService(
            factory, vault,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(factory, k8s.Object),
            new EntKube.Web.Modules.Api.DeliveryApi(factory),
            NullLogger<CertificateDistributionService>.Instance));
        Services.AddSingleton(toasts);
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs());

        // The environment's unregister confirmation records who unregistered it.
        Services.AddScoped<CurrentActor>();
    }

    public new void Dispose()
    {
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

    // The person's role changes while the page stays open: the page re-renders with what is left.
    private Task LowerToAsync<TComponent>(IRenderedComponent<TComponent> page, EffectivePermissions lowered)
        where TComponent : IComponent =>
        page.InvokeAsync(() => permissions.NotifyChangedAsync(lowered));

    private static IElement ButtonSaying<TComponent>(IRenderedComponent<TComponent> page, string text)
        where TComponent : IComponent =>
        page.FindAll("button").First(b => b.TextContent.Trim() == text);

    private string LastToast() => toasts.Toasts.Last().Message;

    // ───────────────────────────── Environments ─────────────────────────────

    private async Task<IRenderedComponent<EnvironmentTab>> ConfirmUnregisteringAsync()
    {
        IRenderedComponent<EnvironmentTab> tab = Render<EnvironmentTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("production"));

        await tab.InvokeAsync(() => tab.Find("button[title='Unregister environment (no cluster is touched)']").Click());

        // The confirmation reads what unregistering would mean before it offers the button.
        tab.WaitForElement("[data-test=unregister-plain]");
        return tab;
    }

    [Fact]
    public async Task An_environment_is_not_unregistered_by_someone_whose_role_was_lowered_while_the_page_was_open()
    {
        IRenderedComponent<EnvironmentTab> tab = await ConfirmUnregisteringAsync();

        await LowerToAsync(tab, Holding((TenantFeature.Environments, AccessLevel.Edit)));
        await tab.InvokeAsync(() => ButtonSaying(tab, "Unregister").Click());

        using ApplicationDbContext db = factory.CreateDbContext();
        db.Environments.AsNoTracking().Should().Contain(e => e.Id == envId, "Edit is not enough to make EntKube forget an environment");
        LastToast().Should().Be(PermissionGuard.RefusalFor(TenantFeature.Environments, AccessLevel.Manage));
    }

    [Fact]
    public async Task Whoever_manages_environments_unregisters_one()
    {
        IRenderedComponent<EnvironmentTab> tab = await ConfirmUnregisteringAsync();

        await tab.InvokeAsync(() => ButtonSaying(tab, "Unregister").Click());

        tab.WaitForAssertion(() =>
        {
            using ApplicationDbContext db = factory.CreateDbContext();
            db.Environments.AsNoTracking().Should().NotContain(e => e.Id == envId);
        });
    }

    [Fact]
    public void Below_Manage_the_environment_page_offers_neither_adding_nor_unregistering()
    {
        permissions.NotifyChangedAsync(Holding((TenantFeature.Environments, AccessLevel.Edit))).GetAwaiter().GetResult();

        IRenderedComponent<EnvironmentTab> tab = Render<EnvironmentTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("production"));

        tab.FindAll("input[placeholder^='New environment name']").Should().BeEmpty();
        tab.FindAll("button[title='Unregister environment (no cluster is touched)']").Should().BeEmpty();
    }

    // ───────────────────────────── Clusters ─────────────────────────────

    [Fact]
    public void Only_whoever_may_create_clusters_is_offered_a_new_one_or_registering_one()
    {
        permissions.NotifyChangedAsync(Holding((TenantFeature.Clusters, AccessLevel.Edit))).GetAwaiter().GetResult();
        IRenderedComponent<ClustersTab> editor = Render<ClustersTab>(p => p.Add(c => c.TenantId, tenantId).Add(c => c.TenantSlug, "entit"));
        editor.WaitForAssertion(() => editor.Markup.Should().Contain("No clusters registered"));

        editor.Markup.Should().NotContain("section=new-cluster", "the link would open a section that refuses below Clusters: Manage");
        editor.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Register existing"));

        // The positive control: the same page, at the top level, offers both.
        permissions.NotifyChangedAsync(Holding((TenantFeature.Clusters, AccessLevel.Manage))).GetAwaiter().GetResult();
        IRenderedComponent<ClustersTab> manager = Render<ClustersTab>(p => p.Add(c => c.TenantId, tenantId).Add(c => c.TenantSlug, "entit"));
        manager.WaitForAssertion(() => manager.Markup.Should().Contain("section=new-cluster"));
        manager.FindAll("button").Should().Contain(b => b.TextContent.Contains("Register existing"));
    }

    // ───────────────────────────── Certificates ─────────────────────────────

    private static CertificateBundle NewCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=example.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

        return new CertificateBundle { Certificate = cert.ExportCertificatePem(), PrivateKey = rsa.ExportPkcs8PrivateKeyPem() };
    }

    private async Task<IRenderedComponent<CertificatesTab>> ConfirmDeletingACertificateAsync()
    {
        (bool ok, string? error, _) = await vault.SetTenantCertificateAsync(tenantId, "wildcard", NewCertificate());
        ok.Should().BeTrue(error ?? "");

        IRenderedComponent<CertificatesTab> tab = Render<CertificatesTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("wildcard"));

        await tab.InvokeAsync(() => tab.Find("button.btn-outline-danger").Click());
        return tab;
    }

    [Fact]
    public async Task A_certificate_is_not_deleted_by_someone_whose_role_was_lowered_to_Edit()
    {
        IRenderedComponent<CertificatesTab> tab = await ConfirmDeletingACertificateAsync();

        await LowerToAsync(tab, Holding((TenantFeature.Secrets, AccessLevel.Edit)));
        await tab.InvokeAsync(() => ButtonSaying(tab, "Confirm").Click());

        (await vault.GetTenantCertificatesAsync(tenantId)).Should().ContainSingle("deleting a certificate is permanent, so Edit is not enough");
        LastToast().Should().Be(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.Manage));
    }

    [Fact]
    public async Task Whoever_manages_secrets_deletes_a_certificate()
    {
        IRenderedComponent<CertificatesTab> tab = await ConfirmDeletingACertificateAsync();

        await tab.InvokeAsync(() => ButtonSaying(tab, "Confirm").Click());

        (await vault.GetTenantCertificatesAsync(tenantId)).Should().BeEmpty();
    }

    // ───────────────────────────── Cloud connections ─────────────────────────────

    private async Task<(IRenderedComponent<CloudConnectionsPanel> Panel, Guid ConnectionId)> ConfirmDeletingAConnectionAsync()
    {
        Guid connectionId = Guid.NewGuid();

        using (ApplicationDbContext db = factory.CreateDbContext())
        {
            db.OpenStackConnections.Add(new OpenStackConnection
            {
                Id = connectionId, TenantId = tenantId, Name = "cleura-sto2", AuthUrl = "https://keystone.invalid.test/v3",
            });
            db.SaveChanges();
        }

        IRenderedComponent<CloudConnectionsPanel> panel = Render<CloudConnectionsPanel>(p => p.Add(c => c.TenantId, tenantId));
        panel.WaitForAssertion(() => panel.Markup.Should().Contain("cleura-sto2"));

        await panel.InvokeAsync(() => panel.Find("button[aria-label='Delete OpenStack connection cleura-sto2']").Click());
        return (panel, connectionId);
    }

    [Fact]
    public async Task A_cloud_connection_is_not_deleted_by_someone_whose_role_was_lowered_to_Edit()
    {
        (IRenderedComponent<CloudConnectionsPanel> panel, Guid connectionId) = await ConfirmDeletingAConnectionAsync();

        await LowerToAsync(panel, Holding((TenantFeature.Clusters, AccessLevel.Edit), (TenantFeature.Storage, AccessLevel.Manage)));
        await panel.InvokeAsync(() => ButtonSaying(panel, "Delete").Click());

        using ApplicationDbContext db = factory.CreateDbContext();
        db.OpenStackConnections.AsNoTracking().Should().Contain(c => c.Id == connectionId,
            "a cloud connection is Clusters' business wherever the panel is shown, Storage's page included");
        LastToast().Should().Be(PermissionGuard.RefusalFor(TenantFeature.Clusters, AccessLevel.Manage));
    }

    [Fact]
    public async Task Whoever_manages_clusters_deletes_a_cloud_connection()
    {
        (IRenderedComponent<CloudConnectionsPanel> panel, Guid connectionId) = await ConfirmDeletingAConnectionAsync();

        await panel.InvokeAsync(() => ButtonSaying(panel, "Delete").Click());

        using ApplicationDbContext db = factory.CreateDbContext();
        db.OpenStackConnections.AsNoTracking().Should().NotContain(c => c.Id == connectionId);
    }

    // ───────────────────────────── Blueprints ─────────────────────────────

    private const string GrafanaPassword = "s3cret-grafana-admin";

    private async Task<IRenderedComponent<BlueprintsTab>> OpenABlueprintWithAPasswordStepAsync()
    {
        ClusterBlueprint blueprint = await blueprints.CreateBlueprintAsync(tenantId, "baseline", null);
        await blueprints.AddStepAsync(tenantId, blueprint.Id, BlueprintStepType.Component, "kube-prometheus-stack",
            "monitoring", "monitoring", new Dictionary<string, string> { ["grafana-password"] = GrafanaPassword });

        IRenderedComponent<BlueprintsTab> tab = Render<BlueprintsTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("baseline"));

        await tab.InvokeAsync(() => tab.FindAll("button.list-group-item").First(b => b.TextContent.Contains("baseline")).Click());
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("monitoring"));
        return tab;
    }

    [Fact]
    public async Task A_step_holding_a_password_is_not_opened_into_the_page_for_someone_who_may_not_see_secrets()
    {
        permissions.NotifyChangedAsync(Holding((TenantFeature.Lifecycle, AccessLevel.Edit))).GetAwaiter().GetResult();
        IRenderedComponent<BlueprintsTab> tab = await OpenABlueprintWithAPasswordStepAsync();

        await tab.InvokeAsync(() => tab.Find("button[aria-label='Edit step monitoring']").Click());

        tab.Markup.Should().NotContain(GrafanaPassword, "the edit form writes a password parameter into the page");
        LastToast().Should().Be(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.View));
    }

    [Fact]
    public async Task Whoever_may_see_secrets_opens_the_step_with_its_password()
    {
        permissions.NotifyChangedAsync(Holding((TenantFeature.Lifecycle, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View))).GetAwaiter().GetResult();
        IRenderedComponent<BlueprintsTab> tab = await OpenABlueprintWithAPasswordStepAsync();

        await tab.InvokeAsync(() => tab.Find("button[aria-label='Edit step monitoring']").Click());

        tab.Markup.Should().Contain(GrafanaPassword);
    }

    [Fact]
    public async Task A_blueprint_is_not_deleted_by_someone_whose_role_was_lowered_to_Edit()
    {
        IRenderedComponent<BlueprintsTab> tab = await OpenABlueprintWithAPasswordStepAsync();
        await tab.InvokeAsync(() => tab.Find("button[title='Delete blueprint']").Click());

        await LowerToAsync(tab, Holding((TenantFeature.Lifecycle, AccessLevel.Edit)));
        await tab.InvokeAsync(() => ButtonSaying(tab, "Delete blueprint").Click());

        (await blueprints.GetBlueprintsAsync(tenantId)).Should().ContainSingle("deleting a blueprint takes it away for good");
        LastToast().Should().Be(PermissionGuard.RefusalFor(TenantFeature.Lifecycle, AccessLevel.Manage));
    }

    [Fact]
    public async Task Whoever_manages_lifecycle_deletes_a_blueprint()
    {
        IRenderedComponent<BlueprintsTab> tab = await OpenABlueprintWithAPasswordStepAsync();
        await tab.InvokeAsync(() => tab.Find("button[title='Delete blueprint']").Click());

        await tab.InvokeAsync(() => ButtonSaying(tab, "Delete blueprint").Click());

        (await blueprints.GetBlueprintsAsync(tenantId)).Should().BeEmpty();
    }
}
