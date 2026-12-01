using System.Reflection;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The import wizard adopts a workload already running on a cluster. Importing always brings a
/// new deployment into being, but what ELSE it writes depends on what was chosen in the review:
/// Secrets and registry credentials go into the vault, an image-pull secret becomes a new registry
/// credential, an HTTPRoute becomes one of the app's hostnames, a Postgres database the workload
/// uses is adopted, and the server it lives on may be registered as a new database instance.
///
/// <para>The ratchet sees that each of those permissions is asked for; it cannot see WHEN. These
/// tests hold the conditions: whoever may import a deployment, but not change secrets, cannot
/// have the wizard put a registry credential into the vault; whoever may change secrets, but not
/// add registry credentials, cannot have it add one; whoever may import, but not change the app's
/// routes, cannot have it publish a hostname; and whoever may bind databases, but not bring new
/// ones into EntKube, cannot have it register a Postgres server.</para>
/// </summary>
public class ImportWizardGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] RootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(RootKey);
    private readonly ToastService toasts = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly KubernetesCluster cluster;

    // What the person may do, as the page that opened the wizard hands it down; each test says.
    private EffectivePermissions permissions = EffectivePermissions.Nothing;

    public ImportWizardGuardRenderTests()
    {
        cluster = new KubernetesCluster
        {
            Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod-cluster", ApiServerUrl = "https://k8s.example.com",
        };

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
            db.KubernetesClusters.Add(cluster);
            db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Acme AB" });
            db.SaveChanges();
        }

        VaultService vault = testDb.CreateVaultService();
        Mock<IKubernetesClientFactory> k8s = new();
        EntKube.Web.Services.Clusters.ClusterClientFactory clusters = new(testDb.Factory, k8s.Object);
        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);

        Mock<IHttpClientFactory> innerHttp = new();
        innerHttp.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        EntKube.Web.Services.Agents.AgentRegistry agents =
            new(testDb.Factory, NullLogger<EntKube.Web.Services.Agents.AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(innerHttp.Object, agents);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, new ClusterEgressTunnel(NullLogger<ClusterEgressTunnel>.Instance), testDb.Factory);

        DeploymentImportService import = new(
            testDb.Factory,
            clusters,
            new DeploymentService(testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
                new DeploymentStatusNotifier(), NullLogger<DeploymentService>.Instance),
            vault,
            new RegisteredPostgresService(testDb.Factory, vault, clusters,
                new StorageBrowserService(new StorageLinkClientFactory(vault, testDb.Factory, httpFactory, keystone)),
                NullLogger<RegisteredPostgresService>.Instance,
                new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new DockerRegistryService(testDb.Factory, clusters, testDb.Encryption),
            new AppRouteService(testDb.Factory, catalog, NullLogger<AppRouteService>.Instance),
            NullLogger<DeploymentImportService>.Instance);

        Services.AddCascadingValue(_ => permissions);
        Services.AddSingleton(import);
        Services.AddSingleton(new TenantService(testDb.Factory, vault, catalog));
        Services.AddSingleton(toasts);
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    /// <summary>
    /// The wizard at its last step: the scan found <paramref name="preview"/>, the person chose a
    /// customer, an environment and names, and presses Import — whether or not the page would
    /// have let them, which is what a hand-sent event amounts to.
    /// </summary>
    private async Task ImportAsync(ImportPreview preview)
    {
        IRenderedComponent<ImportDeploymentWizard> wizard = Render<ImportDeploymentWizard>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.Cluster, cluster));

        void Set(string field, object value) =>
            typeof(ImportDeploymentWizard).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(wizard.Instance, value);

        Set("preview", preview);
        Set("selectedCustomerId", customerId);
        Set("selectedEnvironmentId", environmentId);
        Set("appName", "journal");
        Set("deploymentName", "journal");

        await wizard.InvokeAsync(() => (Task)typeof(ImportDeploymentWizard)
            .GetMethod("RunImport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(wizard.Instance, [])!);
    }

    private IEnumerable<string> Told => toasts.Toasts.Select(t => t.Message);

    private bool AnythingImported()
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.Apps.AsNoTracking().Any() || db.AppDeployments.AsNoTracking().Any();
    }

    [Fact]
    public async Task Importing_a_deployment_is_not_enough_to_put_its_registry_credential_in_the_vault()
    {
        permissions = Holding((TenantFeature.Deployments, AccessLevel.Manage), (TenantFeature.Secrets, AccessLevel.View));

        await ImportAsync(new ImportPreview
        {
            ClusterId = cluster.Id,
            RegistryCredentials =
            [
                new DetectedRegistryCredential
                {
                    SecretName = "regcred", Namespace = "journal", Server = "registry.example.com",
                    Username = "robot", Password = "s3cret", Import = true,
                },
            ],
        });

        Told.Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.Edit));
        AnythingImported().Should().BeFalse();
    }

    /// <summary>
    /// An image-pull secret chosen for import does not only go into the vault: it becomes a new
    /// registry credential, and EntKube pushes a pull secret from it into the namespace. Adding a
    /// registry credential is the container registry's top level, so being allowed to change
    /// secrets is not enough.
    /// </summary>
    [Fact]
    public async Task Changing_secrets_is_not_enough_to_add_a_registry_credential_while_importing()
    {
        permissions = Holding((TenantFeature.Deployments, AccessLevel.Manage), (TenantFeature.Secrets, AccessLevel.Edit));

        await ImportAsync(new ImportPreview
        {
            ClusterId = cluster.Id,
            RegistryCredentials =
            [
                new DetectedRegistryCredential
                {
                    SecretName = "regcred", Namespace = "journal", Server = "registry.example.com",
                    Username = "robot", Password = "s3cret", Import = true,
                },
            ],
        });

        Told.Should().Contain(PermissionGuard.RefusalFor(TenantFeature.ContainerRegistry, AccessLevel.Manage));
        AnythingImported().Should().BeFalse();
    }

    /// <summary>
    /// An HTTPRoute chosen for import becomes one of the app's hostnames — a route that publishes
    /// the app. Changing an app's routes is Apps: Edit, wherever it is done from.
    /// </summary>
    [Fact]
    public async Task Importing_a_deployment_is_not_enough_to_publish_the_app_on_a_hostname()
    {
        permissions = Holding((TenantFeature.Deployments, AccessLevel.Manage));

        await ImportAsync(new ImportPreview
        {
            ClusterId = cluster.Id,
            Routes =
            [
                new DetectedRoute
                {
                    Hostname = "journal.example.com", Namespace = "journal", Import = true,
                    Rules = [new DetectedRouteRule { ServiceName = "journal", ServicePort = 8080 }],
                },
            ],
        });

        Told.Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Apps, AccessLevel.Edit));
        AnythingImported().Should().BeFalse();
    }

    [Fact]
    public async Task Binding_databases_is_not_enough_to_register_a_postgres_server_while_importing()
    {
        permissions = Holding(
            (TenantFeature.Deployments, AccessLevel.Manage),
            (TenantFeature.Secrets, AccessLevel.Edit),
            (TenantFeature.Databases, AccessLevel.Edit));

        await ImportAsync(new ImportPreview
        {
            ClusterId = cluster.Id,
            PostgresConnections =
            [
                new DetectedPostgres
                {
                    Source = "journal/db-credentials", Host = "pg.journal.svc", Database = "journal",
                    Username = "journal", Password = "pw", Action = PostgresImportAction.RegisterAndImport,
                    AdminPassword = "superuser-pw",
                },
            ],
        });

        Told.Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Databases, AccessLevel.Manage));
        AnythingImported().Should().BeFalse();
    }
}
