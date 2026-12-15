using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The app page's most consequential changes, clicked as a person would: deleting a registry
/// credential, revealing its password, scaling and deleting in the resource tree, and showing a
/// Secret's YAML. Each is refused for someone who may only look, and still works for whoever may
/// make it — on the tenant page by the person's permissions, in the portal by the customer's role.
///
/// <para>Not rendered here, and held by <see cref="AppPageWriteGuardTests"/> instead:
/// <c>AppEnvironmentDetail</c> (it injects eighteen services) and <c>PortalSecretsDetail</c>
/// (its <c>AppSecretSyncService</c> needs every data service in turn).</para>
/// </summary>
public class AppPageGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private const string RegistryPassword = "pull-secret-9731";

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly DockerRegistryService registries;
    private readonly ToastService toasts = new();
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Nothing;

    public AppPageGuardRenderTests()
    {
        Services.AddCascadingValue(_ => permissions);

        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Acme AB" };
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{Guid.NewGuid():N}" });
        db.Customers.Add(customer);
        db.Apps.Add(new App { Id = appId, CustomerId = customer.Id, Name = "Journalportalen" });
        db.SaveChanges();

        VaultService vault = testDb.CreateVaultService();
        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();

        ClusterClientFactory clusters = new(testDb.Factory, k8s.Object);
        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);
        registries = new DockerRegistryService(testDb.Factory, clusters, testDb.Encryption);

        Services.AddSingleton(vault);
        Services.AddSingleton(registries);
        Services.AddSingleton(new TenantService(testDb.Factory, vault, catalog));
        Services.AddSingleton(new AppGovernanceService(testDb.Factory, clusters, catalog, NullLogger<AppGovernanceService>.Instance));
        Services.AddSingleton(toasts);

        Microsoft.Extensions.Configuration.IConfiguration none = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        EntKube.Web.Services.ClusterChanges.ClusterChangeGate gate = new(none, NullLogger<EntKube.Web.Services.ClusterChanges.ClusterChangeGate>.Instance);
        Services.AddSingleton(new KubernetesOperationsService(
            testDb.Factory,
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new KyvernoPolicyService(testDb.Factory, k8s.Object, clusters, gate, catalog, NullLogger<KyvernoPolicyService>.Instance),
            gate,
            clusters,
            catalog,
            new EntKube.Web.Services.Rollouts.NoOpRolloutStarter(),
            NullLogger<KubernetesOperationsService>.Instance));

        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    private bool Told(string refusal) => toasts.Toasts.Any(t => t.Message == refusal);

    // ───────────────────────────── Registry credentials ─────────────────────────────

    private async Task<DockerRegistryCredential> ACredentialAsync() =>
        await registries.CreateAsync(tenantId, appId, "harbor-pull", DockerRegistryType.Generic,
            "registry.example.com", "robot", RegistryPassword, email: null);

    private IRenderedComponent<DockerRegistriesPanel> RegistriesPanel(bool inPortal = false, bool portalAdmin = false)
    {
        IRenderedComponent<DockerRegistriesPanel> panel = Render<DockerRegistriesPanel>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.AppId, appId)
            .Add(c => c.IsPortalView, inPortal)
            .Add(c => c.IsAdmin, portalAdmin));

        panel.WaitForAssertion(() => panel.Markup.Should().Contain("harbor-pull"));
        return panel;
    }

    private static async Task DeleteTheCredentialAsync(IRenderedComponent<DockerRegistriesPanel> panel)
    {
        await panel.InvokeAsync(() => panel.Find("button[title='Delete']").Click());
        await panel.InvokeAsync(() => panel.FindAll("button").First(b => b.TextContent.Trim() == "Confirm").Click());
    }

    private bool CredentialStillThere(Guid id) =>
        db.DockerRegistryCredentials.AsNoTracking().Any(c => c.Id == id);

    [Fact]
    public async Task Changing_registry_credentials_is_not_enough_to_delete_one()
    {
        DockerRegistryCredential credential = await ACredentialAsync();
        permissions = Holding((TenantFeature.ContainerRegistry, AccessLevel.Edit));

        await DeleteTheCredentialAsync(RegistriesPanel());

        CredentialStillThere(credential.Id).Should().BeTrue();
        Told(PermissionGuard.RefusalFor(TenantFeature.ContainerRegistry, AccessLevel.Manage)).Should().BeTrue();
    }

    [Fact]
    public async Task Whoever_runs_the_registries_deletes_a_credential()
    {
        DockerRegistryCredential credential = await ACredentialAsync();
        permissions = Holding((TenantFeature.ContainerRegistry, AccessLevel.Manage));

        await DeleteTheCredentialAsync(RegistriesPanel());

        CredentialStillThere(credential.Id).Should().BeFalse();
    }

    [Fact]
    public async Task A_portal_admin_deletes_a_credential_although_the_portal_hands_down_no_permissions()
    {
        // The portal has no tenant permissions to hand down. Its admins must not be refused for
        // lacking what was never theirs to hold.
        DockerRegistryCredential credential = await ACredentialAsync();
        permissions = EffectivePermissions.Nothing;

        await DeleteTheCredentialAsync(RegistriesPanel(inPortal: true, portalAdmin: true));

        CredentialStillThere(credential.Id).Should().BeFalse();
    }

    [Fact]
    public async Task Seeing_the_registries_is_not_enough_to_reveal_a_password()
    {
        await ACredentialAsync();
        permissions = Holding((TenantFeature.ContainerRegistry, AccessLevel.Manage));

        IRenderedComponent<DockerRegistriesPanel> panel = RegistriesPanel();
        await panel.InvokeAsync(() => panel.Find("button[title='Reveal password']").Click());

        panel.Markup.Should().NotContain(RegistryPassword);
        Told(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.View)).Should().BeTrue();
    }

    [Fact]
    public async Task Whoever_may_see_secrets_reveals_a_password()
    {
        await ACredentialAsync();
        permissions = Holding((TenantFeature.ContainerRegistry, AccessLevel.View), (TenantFeature.Secrets, AccessLevel.View));

        IRenderedComponent<DockerRegistriesPanel> panel = RegistriesPanel();
        await panel.InvokeAsync(() => panel.Find("button[title='Reveal password']").Click());

        panel.WaitForAssertion(() => panel.Markup.Should().Contain(RegistryPassword));
    }

    // ───────────────────────────── The resource tree ─────────────────────────────

    private static List<DeploymentResource> AWorkload() =>
    [
        new DeploymentResource
        {
            Id = Guid.NewGuid(), Group = "apps", Version = "v1", Kind = "Deployment", Name = "web",
            HealthStatus = HealthStatus.Healthy, StatusMessage = "2/2 ready",
            ChildResources =
            [
                new DeploymentResource
                {
                    Id = Guid.NewGuid(), Group = "", Version = "v1", Kind = "Pod", Name = "web-7d9f-abcde",
                    HealthStatus = HealthStatus.Healthy,
                },
            ],
        },
        new DeploymentResource
        {
            Id = Guid.NewGuid(), Group = "", Version = "v1", Kind = "Secret", Name = "db-creds",
            HealthStatus = HealthStatus.Healthy,
        },
    ];

    private IRenderedComponent<ResourceTreePanel> Tree(CustomerAccessRole? portalRole) =>
        Render<ResourceTreePanel>(p => p
            .Add(c => c.Loading, false)
            .Add(c => c.Resources, AWorkload())
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.DeploymentId, Guid.NewGuid())
            .Add(c => c.AccessRole, portalRole));

    [Fact]
    public async Task A_portal_operator_cannot_scale_from_a_page_drawn_for_an_admin()
    {
        // The page was drawn while the customer was an Admin, and the scale panel is open. By the
        // time Apply is pressed they are an Operator: the click still reaches the handler, which
        // asks again.
        IRenderedComponent<ResourceTreePanel> tree = Tree(CustomerAccessRole.Admin);
        await tree.InvokeAsync(() => tree.Find("button[title='Scale']").Click());

        tree.Render(p => p.Add(c => c.AccessRole, CustomerAccessRole.Operator));
        await tree.InvokeAsync(() => tree.FindAll("button").First(b => b.TextContent.Trim() == "Apply").Click());

        Told(PortalRoleRules.RefusalFor(CustomerAccessRole.Admin)).Should().BeTrue();
        tree.Markup.Should().NotContain("Scale failed");
    }

    [Fact]
    public async Task A_portal_viewer_cannot_delete_a_pod_from_a_page_drawn_for_an_operator()
    {
        IRenderedComponent<ResourceTreePanel> tree = Tree(CustomerAccessRole.Operator);
        await tree.InvokeAsync(() => tree.Find("button[title='Delete']").Click());

        tree.Render(p => p.Add(c => c.AccessRole, CustomerAccessRole.Viewer));
        await tree.InvokeAsync(() => tree.FindAll("button").First(b => b.TextContent.Trim() == "Delete").Click());

        Told(PortalRoleRules.RefusalFor(CustomerAccessRole.Operator)).Should().BeTrue();
        toasts.Toasts.Should().NotContain(t => t.Message.StartsWith("Failed to delete"));
    }

    [Fact]
    public void A_portal_viewer_is_offered_nothing_that_changes_the_workload()
    {
        IRenderedComponent<ResourceTreePanel> tree = Tree(CustomerAccessRole.Viewer);

        tree.FindAll("button[title='Restart'], button[title='Scale'], button[title='Delete']").Should().BeEmpty();
        tree.FindAll("button[title='Logs']").Should().NotBeEmpty();
    }

    [Fact]
    public void ResourceTree_WorkloadWithPods_OffersTheLogsOfAllItsPods()
    {
        // Act
        IRenderedComponent<ResourceTreePanel> tree = Tree(CustomerAccessRole.Viewer);

        // Assert — the Deployment has a pod beneath it, the Secret has none
        tree.FindAll("button[data-workload-logs]").Should().ContainSingle();
    }

    [Fact]
    public void On_the_tenant_page_seeing_deployments_is_not_enough_to_be_offered_a_restart()
    {
        // Before, the tenant page handed the tree no role at all, and no role meant everything.
        permissions = Holding((TenantFeature.Deployments, AccessLevel.View));

        IRenderedComponent<ResourceTreePanel> tree = Tree(portalRole: null);

        tree.FindAll("button[title='Restart'], button[title='Scale'], button[title='Delete']").Should().BeEmpty();
    }

    [Fact]
    public void On_the_tenant_page_whoever_runs_deployments_is_offered_a_restart()
    {
        permissions = Holding((TenantFeature.Deployments, AccessLevel.Edit));

        IRenderedComponent<ResourceTreePanel> tree = Tree(portalRole: null);

        tree.FindAll("button[title='Restart']").Should().NotBeEmpty();
    }

    [Fact]
    public async Task On_the_tenant_page_a_secrets_yaml_needs_secrets_view()
    {
        permissions = Holding((TenantFeature.Deployments, AccessLevel.Manage));

        IRenderedComponent<ResourceTreePanel> tree = Tree(portalRole: null);
        await tree.InvokeAsync(() => tree.Find("button[aria-label='View YAML for db-creds']").Click());

        Told(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.View)).Should().BeTrue();
    }

    [Fact]
    public async Task On_the_tenant_page_a_workloads_yaml_needs_nothing_more()
    {
        permissions = Holding((TenantFeature.Deployments, AccessLevel.View));

        IRenderedComponent<ResourceTreePanel> tree = Tree(portalRole: null);
        await tree.InvokeAsync(() => tree.Find("button[aria-label='View YAML for web']").Click());

        Told(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.View)).Should().BeFalse();
    }
}
