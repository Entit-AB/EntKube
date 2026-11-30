using System.Reflection;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The Manifests tab of the app page, as the page itself handles it — not only the helper that
/// blanks a Secret. A stored Secret manifest holds its values in the clear; somebody who may open
/// deployments but may not see secret values must never have them in the page, must not open the
/// blanked copy for editing, and must not save over the Secret.
///
/// <para>The app page injects eighteen services, too many to render here, so the page is built
/// bare and handed only what the Manifests tab uses: its deployment service, its toasts, the
/// person's permissions, the tenant and the selected deployment. Its handlers are then called the
/// way an event calls them — whether or not the page offered the button, which is what a stale
/// page or a hand-sent event amounts to.</para>
/// </summary>
public class AppPageManifestsWiringTests : IDisposable
{
    private const string SecretPassword = "super-secret-4711";

    private const string SecretManifest = $"""
        apiVersion: v1
        kind: Secret
        metadata:
          name: db-creds
        type: Opaque
        stringData:
          password: {SecretPassword}
        """;

    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly DeploymentService deployments;
    private readonly ToastService toasts = new();

    private Guid tenantId;
    private AppDeployment deployment = null!;
    private DeploymentManifest secret = null!;
    private App storedApp = null!;
    private Data.Environment storedEnvironment = null!;

    public AppPageManifestsWiringTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        TestDbContextFactory factory = new(connection);
        deployments = new DeploymentService(factory, new AuditService(factory, new EntKube.Web.Modules.Api.DeliveryApi(factory)),
            new DeploymentStatusNotifier(), NullLogger<DeploymentService>.Instance);
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── The scene: one app with one YAML deployment, and a Secret stored among its manifests ──

    private async Task StoreASecretManifestAsync()
    {
        tenantId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });

        Data.Environment environment = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "production" };
        db.Environments.Add(environment);
        storedEnvironment = environment;

        KubernetesCluster cluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EnvironmentId = environment.Id,
            Name = "prod-cluster",
            ApiServerUrl = "https://k8s.example.com"
        };
        db.KubernetesClusters.Add(cluster);

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Acme AB" };
        db.Customers.Add(customer);

        App app = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = "billing-api" };
        db.Apps.Add(app);
        storedApp = app;
        db.SaveChanges();

        deployment = await deployments.CreateDeploymentAsync(
            tenantId, app.Id, "billing", DeploymentType.Yaml, environment.Id, cluster.Id, "billing");

        // Recorded under another kind on purpose: the YAML is what is applied, and it is a Secret.
        secret = await deployments.AddManifestAsync(tenantId, deployment.Id, "Opaque", "db-creds", SecretManifest, sortOrder: 1);
    }

    /// <summary>The app page, built bare, for somebody holding exactly these permissions.</summary>
    private AppEnvironmentDetail PageFor(params (TenantFeature Feature, AccessLevel Level)[] grants)
    {
        // The parameters are set as the renderer sets them, from outside: setting a component's
        // parameter in code is what the Blazor analyzer warns about, and rightly so in a page.
        // The page cannot be built at all without the app and environment it shows, which the
        // compiler insists on in the initializer; the rest is set from outside as above.
#pragma warning disable BL0005
        AppEnvironmentDetail page = new() { App = storedApp, Environment = storedEnvironment };
#pragma warning restore BL0005
        Member("TenantId").SetValue(page, tenantId);
        Member("Permissions").SetValue(page, EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level)));
        Member("DeploymentService").SetValue(page, deployments);
        Member("Toasts").SetValue(page, toasts);
        Field("selectedDeployment").SetValue(page, deployment);

        return page;
    }

    private static Task Handle(AppEnvironmentDetail page, string handler, params object[] args) =>
        (Task)typeof(AppEnvironmentDetail)
            .GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, args)!;

    private static void StartEditing(AppEnvironmentDetail page, DeploymentManifest manifest) =>
        typeof(AppEnvironmentDetail)
            .GetMethod("StartEditManifest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, [manifest]);

    private static List<DeploymentManifest> ManifestsIn(AppEnvironmentDetail page) =>
        (List<DeploymentManifest>)Field("manifests").GetValue(page)!;

    private static FieldInfo Field(string name) =>
        typeof(AppEnvironmentDetail).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException(
            $"AppEnvironmentDetail has no private field '{name}' — this test reaches into the page's "
            + "own state and has to be updated with it.");

    private static PropertyInfo Member(string name) =>
        typeof(AppEnvironmentDetail).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new InvalidOperationException($"AppEnvironmentDetail has no injected '{name}'.");

    private void ToldItNeeds(TenantFeature feature, AccessLevel level) =>
        toasts.Toasts.Select(t => t.Message).Should().Contain(PermissionGuard.RefusalFor(feature, level));

    private string StoredYaml() =>
        db.DeploymentManifests.AsNoTracking().Single(m => m.Id == secret.Id).YamlContent;

    // ── Loading ──

    [Fact]
    public async Task Without_secrets_view_the_page_never_holds_a_stored_secrets_values()
    {
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit));

        await Handle(page, "LoadManifests");

        DeploymentManifest shown = ManifestsIn(page).Should().ContainSingle().Which;
        shown.YamlContent.Should().NotContain(SecretPassword);
        shown.YamlContent.Should().Contain("password: [REDACTED]");
    }

    [Fact]
    public async Task With_secrets_view_the_page_holds_the_secret_as_stored()
    {
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));

        await Handle(page, "LoadManifests");

        ManifestsIn(page).Should().ContainSingle().Which.YamlContent.Should().Contain(SecretPassword);
    }

    // ── Opening for editing ──

    [Fact]
    public async Task Without_secrets_view_a_secret_manifest_does_not_open_for_editing()
    {
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit));
        await Handle(page, "LoadManifests");

        StartEditing(page, ManifestsIn(page)[0]);

        Field("editingManifestId").GetValue(page).Should().BeNull("the blanked copy must never reach the editor");
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.View);
    }

    // ── Saving ──

    [Fact]
    public async Task Without_secrets_edit_saving_over_a_secret_manifest_is_refused()
    {
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));
        await Handle(page, "LoadManifests");

        // A save sent by hand for the Secret, with whatever the editor holds.
        Field("editManifestYaml").SetValue(page, "apiVersion: v1\nkind: Secret\nstringData:\n  password: replaced\n");
        await Handle(page, "SaveManifest", secret.Id);

        StoredYaml().Should().Be(SecretManifest, "the stored Secret must be untouched");
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }

    [Fact]
    public async Task Without_secrets_edit_a_secrets_yaml_cannot_be_saved_into_another_manifest()
    {
        await StoreASecretManifestAsync();
        DeploymentManifest service = await deployments.AddManifestAsync(
            tenantId, deployment.Id, "Service", "billing", "apiVersion: v1\nkind: Service\n", sortOrder: 2);
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));
        await Handle(page, "LoadManifests");

        // Turning a Service manifest into a Secret writes secret values just the same.
        Field("editManifestYaml").SetValue(page, "apiVersion: v1\nkind: Secret\nstringData:\n  password: planted\n");
        await Handle(page, "SaveManifest", service.Id);

        db.DeploymentManifests.AsNoTracking().Single(m => m.Id == service.Id).YamlContent.Should().NotContain("planted");
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }

    [Fact]
    public async Task With_secrets_edit_a_secret_manifest_is_saved()
    {
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.Edit));
        await Handle(page, "LoadManifests");

        string changed = SecretManifest.Replace(SecretPassword, "rotated-0815");
        Field("editManifestYaml").SetValue(page, changed);
        await Handle(page, "SaveManifest", secret.Id);

        StoredYaml().Should().Be(changed);
    }

    [Fact]
    public async Task Without_secrets_edit_a_secret_manifest_cannot_be_overwritten_with_something_that_is_not_a_secret()
    {
        // The attack: somebody who may see the Secret but not change it sends a save for the
        // Secret's manifest with a harmless-looking ConfigMap. The new YAML is not a Secret, but
        // saving it still throws the Secret's values away.
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));
        await Handle(page, "LoadManifests");

        Field("editManifestYaml").SetValue(page, "apiVersion: v1\nkind: ConfigMap\n");
        await Handle(page, "SaveManifest", secret.Id);

        StoredYaml().Should().Be(SecretManifest, "the stored Secret must be untouched");
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }

    [Fact]
    public async Task With_deployments_edit_alone_an_ordinary_manifest_is_still_saved()
    {
        // The Secrets condition is about Secrets only: somebody who may change deployments still
        // saves a Service manifest without being asked for anything more.
        await StoreASecretManifestAsync();
        DeploymentManifest service = await deployments.AddManifestAsync(
            tenantId, deployment.Id, "Service", "billing", "apiVersion: v1\nkind: Service\n", sortOrder: 2);
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit));
        await Handle(page, "LoadManifests");

        string changed = "apiVersion: v1\nkind: Service\nmetadata:\n  name: billing\n";
        Field("editManifestYaml").SetValue(page, changed);
        await Handle(page, "SaveManifest", service.Id);

        db.DeploymentManifests.AsNoTracking().Single(m => m.Id == service.Id).YamlContent.Should().Be(changed);
        toasts.Toasts.Should().BeEmpty("nothing was refused");
    }

    // ── Adding and removing ──

    /// <summary>Fills in the page's add-manifest form, as the person would.</summary>
    private static void FillAddForm(AppEnvironmentDetail page, string kind, string name, string yaml)
    {
        object form = Field("addManifestModel").GetValue(page)!;
        form.GetType().GetProperty("Kind")!.SetValue(form, kind);
        form.GetType().GetProperty("Name")!.SetValue(form, name);
        form.GetType().GetProperty("Yaml")!.SetValue(form, yaml);
    }

    [Fact]
    public async Task Without_secrets_edit_a_secret_manifest_cannot_be_added()
    {
        // Adding a manifest whose YAML is a Secret stores secret values, whatever kind it is
        // recorded under.
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));
        await Handle(page, "LoadManifests");

        FillAddForm(page, "Opaque", "planted-creds", "apiVersion: v1\nkind: Secret\nstringData:\n  password: planted\n");
        await Handle(page, "AddManifest");

        db.DeploymentManifests.AsNoTracking().Where(m => m.DeploymentId == deployment.Id)
            .Select(m => m.Name).Should().NotContain("planted-creds");
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }

    [Fact]
    public async Task Without_secrets_edit_a_secret_manifest_cannot_be_removed()
    {
        // Removing a stored Secret manifest takes its values away, which is changing a secret too.
        await StoreASecretManifestAsync();
        AppEnvironmentDetail page = PageFor((TenantFeature.Deployments, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));
        await Handle(page, "LoadManifests");

        await Handle(page, "DeleteManifest", secret.Id);

        StoredYaml().Should().Be(SecretManifest, "the stored Secret must still be there");
        ToldItNeeds(TenantFeature.Secrets, AccessLevel.Edit);
    }
}
