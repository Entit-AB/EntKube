using System.Reflection;
using System.Security.Claims;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Adoption;
using EntKube.Web.Services.Upgrades;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The most consequential writes on an application's page, rendered and reached the way a
/// person reaches them — and the way somebody with a stale page or a hand-sent event does: the
/// handler is called whether or not its button was offered. Each refusal must leave the data as
/// it was and tell the person which permission (or, in the customer portal, which role) it needed.
/// </summary>
public class AppPartsGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly ToastService toasts = new();

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid deploymentId = Guid.NewGuid();

    // What the person may do, as the tenant page hands it down; each test says.
    private EffectivePermissions permissions = EffectivePermissions.Nothing;

    public AppPartsGuardRenderTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod-cluster", ApiServerUrl = "https://k8s.example.com",
        });
        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Acme AB" });
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "Journalportalen" });
        db.AppEnvironments.Add(new AppEnvironment { AppId = appId, EnvironmentId = environmentId });
        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "journal", Type = DeploymentType.Yaml,
            EnvironmentId = environmentId, ClusterId = clusterId, Namespace = "journal", IsManaged = true,
        });
        db.SaveChanges();

        VaultService vault = testDb.CreateVaultService();
        Mock<IKubernetesClientFactory> k8s = new();
        Microsoft.Extensions.Configuration.IConfiguration none = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        EntKube.Web.Services.ClusterChanges.ClusterChangeGate gate = new(none, NullLogger<EntKube.Web.Services.ClusterChanges.ClusterChangeGate>.Instance);
        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);

        Services.AddCascadingValue(_ => permissions);
        Services.AddSingleton(testDb.Factory);
        Services.AddSingleton<IDbContextFactory<EntKube.Web.Data.Modules.DeliveryDbContext>>(testDb.Factory);
        Services.AddSingleton(toasts);
        Services.AddSingleton(vault);
        Services.AddSingleton(new TenantService(testDb.Factory, vault, catalog));
        Services.AddSingleton(new KubernetesOperationsService(
            testDb.Factory,
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new KyvernoPolicyService(testDb.Factory, k8s.Object,
                new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object), gate,
                catalog, NullLogger<KyvernoPolicyService>.Instance),
            gate,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            catalog,
            new EntKube.Web.Services.Rollouts.NoOpRolloutStarter(),
            NullLogger<KubernetesOperationsService>.Instance));
        Services.AddSingleton(new ConnectivityGraphService(
            testDb.Factory, TestServices.NoClusterAccess, catalog, NullLogger<ConnectivityGraphService>.Instance));
        Services.AddSingleton(new OutboundMtlsService(testDb.Factory, vault, NullLogger<OutboundMtlsService>.Instance));
        Services.AddSingleton(new TailscaleService(TestServices.NoClusterAccess, catalog));
        Services.AddSingleton(new DriftDetectionService(testDb.Factory, TestServices.NoClusterAccess, NullLogger<DriftDetectionService>.Instance));
        Services.AddSingleton(new DriftAdoptionService(testDb.Factory, TestServices.NoClusterAccess, NullLogger<DriftAdoptionService>.Instance));
        Services.AddSingleton(new DriftScanCache());
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SignedInAs : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, "anna")], "test"))));
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    /// <summary>
    /// Calls a handler the way an event does — whether or not the page offered its button, which
    /// is exactly what a stale page or a hand-sent event amounts to.
    /// </summary>
    private static Task Handle<T>(IRenderedComponent<T> component, string handler, params object[] args)
        where T : IComponent =>
        component.InvokeAsync(() => (Task)typeof(T)
            .GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(component.Instance, args)!);

    private void ToldItNeeds(TenantFeature feature, AccessLevel level) =>
        toasts.Toasts.Select(t => t.Message).Should().Contain(PermissionGuard.RefusalFor(feature, level));

    private void ToldItNeedsTheRole(CustomerAccessRole role) =>
        toasts.Toasts.Select(t => t.Message).Should().Contain(PortalRoleGuard.RefusalFor(role));

    private bool AppExists() => db.Apps.AsNoTracking().Any(a => a.Id == appId);

    private bool AppIsLinked() =>
        db.AppEnvironments.AsNoTracking().Any(ae => ae.AppId == appId && ae.EnvironmentId == environmentId);

    // ───────────────────────────── The application's header ─────────────────────────────

    private IRenderedComponent<AppDetail> RenderApp()
    {
        App app = db.Apps.AsNoTracking().Single(a => a.Id == appId);
        return Render<AppDetail>(p => p.Add(c => c.App, app).Add(c => c.TenantId, tenantId).Add(c => c.ShowBackLink, false));
    }

    [Fact]
    public async Task Changing_an_app_is_not_enough_to_unregister_it()
    {
        permissions = Holding((TenantFeature.Apps, AccessLevel.Edit));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "UnregisterApp");

        AppExists().Should().BeTrue();
        ToldItNeeds(TenantFeature.Apps, AccessLevel.Manage);
    }

    [Fact]
    public async Task Whoever_runs_apps_unregisters_one()
    {
        permissions = Holding((TenantFeature.Apps, AccessLevel.Manage));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "UnregisterApp");

        AppExists().Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_an_app_from_the_cluster_also_takes_the_top_level_of_its_deployments()
    {
        permissions = Holding((TenantFeature.Apps, AccessLevel.Manage), (TenantFeature.Deployments, AccessLevel.Edit));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "DeleteAppFromCluster");

        AppExists().Should().BeTrue();
        db.AppDeployments.AsNoTracking().Any(d => d.Id == deploymentId).Should().BeTrue();
        ToldItNeeds(TenantFeature.Deployments, AccessLevel.Manage);
    }

    [Fact]
    public async Task Deleting_an_app_from_the_cluster_takes_the_top_level_of_the_app_too()
    {
        permissions = Holding((TenantFeature.Apps, AccessLevel.Edit), (TenantFeature.Deployments, AccessLevel.Manage));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "DeleteAppFromCluster");

        AppExists().Should().BeTrue();
        ToldItNeeds(TenantFeature.Apps, AccessLevel.Manage);
    }

    [Fact]
    public async Task Unlinking_an_environment_drops_its_namespace_and_takes_the_apps_top_level()
    {
        permissions = Holding((TenantFeature.Apps, AccessLevel.Edit));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "ToggleEnvironment", environmentId, true);

        AppIsLinked().Should().BeTrue();
        ToldItNeeds(TenantFeature.Apps, AccessLevel.Manage);
    }

    [Fact]
    public async Task Linking_an_environment_is_an_everyday_edit()
    {
        db.AppEnvironments.Remove(db.AppEnvironments.Single(ae => ae.AppId == appId));
        db.SaveChanges();
        permissions = Holding((TenantFeature.Apps, AccessLevel.Edit));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "ToggleEnvironment", environmentId, false);

        AppIsLinked().Should().BeTrue();
    }

    [Fact]
    public async Task Seeing_an_app_is_not_enough_to_link_it()
    {
        db.AppEnvironments.Remove(db.AppEnvironments.Single(ae => ae.AppId == appId));
        db.SaveChanges();
        permissions = Holding((TenantFeature.Apps, AccessLevel.View));
        IRenderedComponent<AppDetail> page = RenderApp();

        await Handle(page, "ToggleEnvironment", environmentId, false);

        AppIsLinked().Should().BeFalse();
        ToldItNeeds(TenantFeature.Apps, AccessLevel.Edit);
    }

    // ───────────────────────────── Connectivity: tenant page and portal ─────────────────────────────

    private Guid SeedRule()
    {
        Guid id = Guid.NewGuid();
        db.ConnectivityRules.Add(new ConnectivityRule
        {
            Id = id, AppId = appId, EnvironmentId = environmentId,
            Direction = ConnectivityDirection.Egress, PeerType = ConnectivityPeerType.Cidr,
            PeerCidr = "10.20.0.0/16", Port = 5432, Protocol = L4Protocol.Tcp,
        });
        db.SaveChanges();
        return id;
    }

    private bool RuleExists(Guid id) => db.ConnectivityRules.AsNoTracking().Any(r => r.Id == id);

    private IRenderedComponent<ConnectivityTab> RenderConnectivity(bool portal, CustomerAccessRole role)
    {
        // The two mTLS panels below the rules have tests of their own; here they are stand-ins.
        ComponentFactories.AddStub<MeshMtlsPanel>();
        ComponentFactories.AddStub<OutboundMtlsPanel>();

        return Render<ConnectivityTab>(p => p
            .Add(c => c.AppId, appId)
            .Add(c => c.EnvironmentId, environmentId)
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.IsPortalView, portal)
            .Add(c => c.AccessRole, role));
    }

    [Fact]
    public async Task Seeing_governance_is_not_enough_to_remove_a_connectivity_rule()
    {
        Guid rule = SeedRule();
        permissions = Holding((TenantFeature.Governance, AccessLevel.View));
        IRenderedComponent<ConnectivityTab> tab = RenderConnectivity(portal: false, CustomerAccessRole.Admin);

        await Handle(tab, "DeleteRule", rule);

        RuleExists(rule).Should().BeTrue();
        ToldItNeeds(TenantFeature.Governance, AccessLevel.Edit);
    }

    [Fact]
    public async Task Whoever_governs_apps_removes_a_connectivity_rule()
    {
        Guid rule = SeedRule();
        permissions = Holding((TenantFeature.Governance, AccessLevel.Edit));
        IRenderedComponent<ConnectivityTab> tab = RenderConnectivity(portal: false, CustomerAccessRole.Viewer);

        await Handle(tab, "DeleteRule", rule);

        RuleExists(rule).Should().BeFalse();
    }

    /// <summary>
    /// The hole this closes: in the portal the connectivity tab hid only its Apply button, and a
    /// customer Viewer could change the app's network rules. The portal role decides there — even
    /// a page somehow handed every tenant permission does not change that.
    /// </summary>
    [Fact]
    public async Task A_portal_viewer_cannot_remove_a_connectivity_rule()
    {
        Guid rule = SeedRule();
        permissions = EffectivePermissions.Everything;
        IRenderedComponent<ConnectivityTab> tab = RenderConnectivity(portal: true, CustomerAccessRole.Viewer);

        await Handle(tab, "DeleteRule", rule);

        RuleExists(rule).Should().BeTrue();
        ToldItNeedsTheRole(CustomerAccessRole.Admin);
    }

    [Fact]
    public async Task A_portal_operator_cannot_declare_internet_egress()
    {
        permissions = EffectivePermissions.Everything;
        IRenderedComponent<ConnectivityTab> tab = RenderConnectivity(portal: true, CustomerAccessRole.Operator);

        await Handle(tab, "AddDep");

        db.ExternalDependencies.AsNoTracking().Any(d => d.AppId == appId).Should().BeFalse();
        ToldItNeedsTheRole(CustomerAccessRole.Admin);
    }

    [Fact]
    public async Task A_portal_admin_removes_a_connectivity_rule()
    {
        Guid rule = SeedRule();
        permissions = EffectivePermissions.Nothing;
        IRenderedComponent<ConnectivityTab> tab = RenderConnectivity(portal: true, CustomerAccessRole.Admin);

        await Handle(tab, "DeleteRule", rule);

        RuleExists(rule).Should().BeFalse();
    }

    // ───────────────────────────── Outbound client certificates ─────────────────────────────

    private IRenderedComponent<OutboundMtlsPanel> RenderOutbound(bool portal, CustomerAccessRole role) =>
        Render<OutboundMtlsPanel>(p => p
            .Add(c => c.AppId, appId)
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.EnvironmentId, environmentId)
            .Add(c => c.IsPortalView, portal)
            .Add(c => c.AccessRole, role));

    private static OutboundMtlsCredential Credential(Guid tenant, Guid app) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenant, AppId = app, Name = "partner-api", Host = "api.partner.com",
    };

    /// <summary>
    /// Applying a client certificate writes it and its private key into the app's namespace.
    /// Governing the app is not enough for that: it is a write of a secret too.
    /// </summary>
    [Fact]
    public async Task Governing_an_app_is_not_enough_to_place_a_private_key_in_its_namespace()
    {
        permissions = Holding((TenantFeature.Governance, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));
        IRenderedComponent<OutboundMtlsPanel> panel = RenderOutbound(portal: false, CustomerAccessRole.Admin);

        await Handle(panel, "Apply", Credential(tenantId, appId));

        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }

    [Fact]
    public async Task Governing_an_app_is_not_enough_to_bind_a_vault_certificate_to_it()
    {
        permissions = Holding((TenantFeature.Governance, AccessLevel.Edit));
        IRenderedComponent<OutboundMtlsPanel> panel = RenderOutbound(portal: false, CustomerAccessRole.Admin);

        await Handle(panel, "AddCredential");

        db.OutboundMtlsCredentials.AsNoTracking().Any().Should().BeFalse();
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }

    /// <summary>
    /// The certificates the panel binds are the TENANT's — every one in its vault, whichever
    /// customer it was issued for — and applying one places its private key in the customer's
    /// namespace. They are not the customer's to place, so in the portal not even a customer's
    /// Admin may, and the panel says so rather than naming a role that would not help.
    /// </summary>
    [Fact]
    public async Task Not_even_a_portal_admin_can_push_a_tenant_certificate_into_the_apps_namespace()
    {
        permissions = EffectivePermissions.Everything;
        IRenderedComponent<OutboundMtlsPanel> panel = RenderOutbound(portal: true, CustomerAccessRole.Admin);

        await Handle(panel, "Apply", Credential(tenantId, appId));

        toasts.Toasts.Select(t => t.Message).Should().Contain(OutboundMtlsPanel.TenantCertificatesAreNotTheCustomers);
    }

    [Fact]
    public async Task Not_even_a_portal_admin_can_bind_a_tenant_certificate_to_the_app()
    {
        permissions = EffectivePermissions.Everything;
        IRenderedComponent<OutboundMtlsPanel> panel = RenderOutbound(portal: true, CustomerAccessRole.Admin);

        await Handle(panel, "AddCredential");

        db.OutboundMtlsCredentials.AsNoTracking().Any().Should().BeFalse();
        toasts.Toasts.Select(t => t.Message).Should().Contain(OutboundMtlsPanel.TenantCertificatesAreNotTheCustomers);
    }

    /// <summary>
    /// Refusing the write is not enough if the page still lists every certificate in the tenant's
    /// vault to the customer: their names say who else the tenant serves. The portal is never
    /// handed the list; the tenant page, which may bind them, is.
    /// </summary>
    [Fact]
    public async Task The_portal_is_never_handed_the_tenants_certificates()
    {
        (string certificatePem, string keyPem) = SelfSignedCertificate("partner-client.example.com");
        (bool imported, _, CertificateBundle? bundle) = CertificateImporter.Import(
            System.Text.Encoding.UTF8.GetBytes(keyPem.Trim() + "\n" + certificatePem.Trim()), "client.pem", null);
        imported.Should().BeTrue();
        (bool stored, string? error, _) = await Services.GetRequiredService<VaultService>()
            .SetTenantCertificateAsync(tenantId, "other-customers-client-cert", bundle!);
        stored.Should().BeTrue(error);

        permissions = Holding((TenantFeature.Governance, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.Edit));
        IRenderedComponent<OutboundMtlsPanel> tenantPage = RenderOutbound(portal: false, CustomerAccessRole.Viewer);
        IRenderedComponent<OutboundMtlsPanel> portal = RenderOutbound(portal: true, CustomerAccessRole.Admin);

        tenantPage.WaitForState(() => !OutboundField<bool>(tenantPage, "loading"));
        portal.WaitForState(() => !OutboundField<bool>(portal, "loading"));

        OutboundField<List<TenantCertificateInfo>>(tenantPage, "certificates")
            .Should().ContainSingle("the tenant page lists the vault's certificates to bind");
        OutboundField<List<TenantCertificateInfo>>(portal, "certificates").Should().BeEmpty();
    }

    private static T OutboundField<T>(IRenderedComponent<OutboundMtlsPanel> panel, string field) =>
        (T)typeof(OutboundMtlsPanel)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(panel.Instance)!;

    private static (string CertificatePem, string KeyPem) SelfSignedCertificate(string commonName)
    {
        using System.Security.Cryptography.RSA rsa = System.Security.Cryptography.RSA.Create(2048);
        System.Security.Cryptography.X509Certificates.CertificateRequest request = new(
            $"CN={commonName}", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using System.Security.Cryptography.X509Certificates.X509Certificate2 certificate =
            request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

        return (certificate.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    // ───────────────────────────── VPN ─────────────────────────────

    /// <summary>An L7 ingress is a new endpoint on the tailnet: running the VPN is not enough.</summary>
    [Fact]
    public async Task Running_the_vpn_is_not_enough_to_create_a_tailnet_ingress()
    {
        permissions = Holding((TenantFeature.VPN, AccessLevel.Edit));
        IRenderedComponent<TailscaleVpnTab> tab = Render<TailscaleVpnTab>(p => p
            .Add(c => c.TenantId, tenantId).Add(c => c.AppId, appId).Add(c => c.EnvironmentId, environmentId));

        await Handle(tab, "CreateIngressAsync");

        ToldItNeeds(TenantFeature.VPN, AccessLevel.Manage);
    }

    // ───────────────────────────── Drift ─────────────────────────────

    private DriftResult Drifted(Guid deployment) => new()
    {
        DeploymentId = deployment, AppName = "Journalportalen", DeploymentName = "journal", State = DriftState.Drifted,
        ClusterId = clusterId, ClusterName = "prod-cluster", Namespace = "journal",
    };

    /// <summary>
    /// Converging overwrites the cluster with the stored manifests — the same apply the
    /// deployment's own page makes. The drift section's permission alone does not allow it.
    /// </summary>
    [Fact]
    public async Task Resolving_drift_alone_is_not_enough_to_overwrite_a_deployment_on_the_cluster()
    {
        permissions = Holding((TenantFeature.Lifecycle, AccessLevel.Edit), (TenantFeature.Deployments, AccessLevel.View));
        IRenderedComponent<DriftTab> tab = Render<DriftTab>(p => p.Add(c => c.TenantId, tenantId));

        await Handle(tab, "ConvergeAsync", Drifted(deploymentId));

        ToldItNeeds(TenantFeature.Deployments, AccessLevel.Edit);
    }

    [Fact]
    public async Task Changing_deployments_alone_is_not_enough_to_resolve_drift()
    {
        permissions = Holding((TenantFeature.Lifecycle, AccessLevel.View), (TenantFeature.Deployments, AccessLevel.Edit));
        IRenderedComponent<DriftTab> tab = Render<DriftTab>(p => p.Add(c => c.TenantId, tenantId));

        await Handle(tab, "ConvergeAsync", Drifted(deploymentId));

        ToldItNeeds(TenantFeature.Lifecycle, AccessLevel.Edit);
    }

    /// <summary>
    /// Adopting resolves drift the other way: the live state overwrites the deployment's stored
    /// manifests. That changes the deployment as surely as converging does, so the drift
    /// section's permission alone is not enough — the person must also be able to change
    /// deployments, and is told so before anything else is looked at.
    /// </summary>
    [Fact]
    public async Task Resolving_drift_alone_is_not_enough_to_overwrite_a_deployments_stored_manifests()
    {
        permissions = Holding((TenantFeature.Lifecycle, AccessLevel.Edit), (TenantFeature.Deployments, AccessLevel.View));
        IRenderedComponent<DriftTab> tab = Render<DriftTab>(p => p.Add(c => c.TenantId, tenantId));

        await Handle(tab, "ConfirmAdoptionAsync");

        ToldItNeeds(TenantFeature.Deployments, AccessLevel.Edit);
    }

    // ───────────────────────────── Rollout watch policies ─────────────────────────────

    private async Task SaveAPolicyAsync()
    {
        IRenderedComponent<RolloutsTab> tab = Render<RolloutsTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("journal"));

        // The deployment's policy form, as the page holds it.
        object form = typeof(RolloutsTab).GetMethod("FormFor", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(tab.Instance, [deploymentId])!;

        await Handle(tab, "SaveAsync", deploymentId, form);
    }

    [Fact]
    public async Task Seeing_rollouts_is_not_enough_to_set_a_watch_policy()
    {
        permissions = Holding((TenantFeature.Lifecycle, AccessLevel.View));

        await SaveAPolicyAsync();

        db.RolloutPolicies.AsNoTracking().Any(p => p.DeploymentId == deploymentId).Should().BeFalse();
        ToldItNeeds(TenantFeature.Lifecycle, AccessLevel.Edit);
    }

    [Fact]
    public async Task Whoever_runs_the_lifecycle_sets_a_watch_policy()
    {
        permissions = Holding((TenantFeature.Lifecycle, AccessLevel.Edit));

        await SaveAPolicyAsync();

        db.RolloutPolicies.AsNoTracking().Any(p => p.DeploymentId == deploymentId).Should().BeTrue();
    }
}
