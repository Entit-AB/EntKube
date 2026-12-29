using System.Text;
using System.Text.RegularExpressions;
using Match = System.Text.RegularExpressions.Match;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Migrating MongoDB data from one cluster to another runs a Job beside the source: it dumps from
/// the source and loads into the target, as each cluster's admin. The Job read both admin passwords
/// from Secrets in its own namespace, but the target's admin password lives in the target's
/// namespace. So a migration into a cluster in any other namespace (and the page offers every
/// cluster of the tenant) started a pod that could never start its last container: Kubernetes
/// reported <c>CreateContainerConfigError</c>, secret not found, and the Job waited forever.
///
/// <para>Now the service reads the target's admin password where it lives and hands it to the Job
/// in a Secret of the Job's own, in the Job's namespace, owned by the Job so that it goes when the
/// Job goes. A target on another Kubernetes cluster is refused: the Job reaches the target by its
/// in-cluster service name, which only resolves inside the target's own Kubernetes cluster.</para>
/// </summary>
public class MongoMigrateTargetPasswordTests : IDisposable
{
    private const string TargetPassword = "the-target-admin-password";
    private const string JobUid = "6f1c8a2e-uid-of-the-job";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly List<string> applied = [];

    private Guid tenantId, clusterId, otherClusterId, sourceId, targetId, databaseId;

    public MongoMigrateTargetPasswordTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        // Every manifest the service applies is kept, and a Job, once applied, has a uid.

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((manifest, _, _) => applied.Add(manifest))
            .ReturnsAsync("applied");

        k8s.Setup(x => x.GetJsonAsync(It.Is<string>(r => r.StartsWith("job.batch/")), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"{{\"metadata\":{{\"uid\":\"{JobUid}\"}}}}");
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── A target in another namespace ──

    [Fact]
    public async Task A_database_migrated_into_another_namespace_hands_its_Job_the_target_password_beside_it()
    {
        await SeedAsync(targetNamespace: "analytics");
        TargetPasswordIs("analytics", TargetPassword);

        await Mongo().MigrateDatabaseAsync(tenantId, sourceId, databaseId, targetId, "orders");

        TheJobCanReadTheTargetPassword(jobNamespace: "databases");
    }

    [Fact]
    public async Task An_external_cluster_migrated_into_another_namespace_hands_its_Job_the_target_password_beside_it()
    {
        await SeedAsync(targetNamespace: "analytics", sourceIsExternal: true);
        SourcePasswordIs("databases", "the-source-admin-password");
        TargetPasswordIs("analytics", TargetPassword);

        await Mongo().MigrateFromExternalToManagedAsync(tenantId, sourceId, targetId);

        TheJobCanReadTheTargetPassword(jobNamespace: "databases");
    }

    /// <summary>
    /// The target in the same namespace worked before, and it still does: the Job's own Secret
    /// holds the same password the target's does.
    /// </summary>
    [Fact]
    public async Task A_database_migrated_within_its_namespace_still_reaches_the_target_password()
    {
        await SeedAsync(targetNamespace: "databases");
        TargetPasswordIs("databases", TargetPassword);

        await Mongo().MigrateDatabaseAsync(tenantId, sourceId, databaseId, targetId, "orders");

        TheJobCanReadTheTargetPassword(jobNamespace: "databases");
    }

    // ── What is refused ──

    [Fact]
    public async Task A_database_migration_to_a_cluster_on_another_Kubernetes_cluster_is_refused_and_runs_nothing()
    {
        await SeedAsync(targetNamespace: "analytics", targetOnOtherKubernetesCluster: true);
        TargetPasswordIs("analytics", TargetPassword);

        Func<Task> migrate = () => Mongo().MigrateDatabaseAsync(tenantId, sourceId, databaseId, targetId, "orders");

        await migrate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another Kubernetes cluster*");
        applied.Should().BeEmpty();
    }

    [Fact]
    public async Task An_external_migration_to_a_cluster_on_another_Kubernetes_cluster_is_refused_and_runs_nothing()
    {
        await SeedAsync(targetNamespace: "analytics", sourceIsExternal: true, targetOnOtherKubernetesCluster: true);
        SourcePasswordIs("databases", "the-source-admin-password");
        TargetPasswordIs("analytics", TargetPassword);

        Func<Task> migrate = () => Mongo().MigrateFromExternalToManagedAsync(tenantId, sourceId, targetId);

        await migrate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another Kubernetes cluster*");
        applied.Should().BeEmpty();
    }

    [Fact]
    public async Task A_migration_whose_target_password_cannot_be_found_is_refused_and_runs_nothing()
    {
        await SeedAsync(targetNamespace: "analytics");

        Func<Task> migrate = () => Mongo().MigrateDatabaseAsync(tenantId, sourceId, databaseId, targetId, "orders");

        await migrate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*new-mongo-admin-password*analytics*");
        applied.Should().BeEmpty();
    }

    /// <summary>
    /// The Secret is owned by the Job, so the Job must exist first. If the Secret cannot be written
    /// after all, a Job is left that would wait forever for it, so the Job is taken back.
    /// </summary>
    [Fact]
    public async Task A_Job_whose_password_cannot_be_handed_over_is_taken_back()
    {
        await SeedAsync(targetNamespace: "analytics");
        TargetPasswordIs("analytics", TargetPassword);

        k8s.Setup(x => x.ApplyManifestAsync(It.Is<string>(m => IsA("Secret")(m)), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("kubectl apply failed: forbidden"));

        Func<Task> migrate = () => Mongo().MigrateDatabaseAsync(tenantId, sourceId, databaseId, targetId, "orders");

        await migrate.Should().ThrowAsync<InvalidOperationException>();
        string job = JobName(applied.Single(IsA("Job")));
        k8s.Verify(x => x.DeleteManifestAsync("job", job, "databases", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── What the Job is given ──

    /// <summary>
    /// The Job reads the target's admin password from a Secret, and that Secret is one the service
    /// applied in the Job's namespace, holding the target's password, owned by the Job.
    /// </summary>
    private void TheJobCanReadTheTargetPassword(string jobNamespace)
    {
        string jobManifest = applied.Single(IsA("Job"));
        Match job = Regex.Match(jobManifest, @"kind: Job\s+metadata:\s+name: (\S+)\s+namespace: (\S+)");
        job.Success.Should().BeTrue("the Job manifest names itself and its namespace");
        job.Groups[2].Value.Should().Be(jobNamespace);

        Match reference = Regex.Match(jobManifest, @"name: TARGET_ADMIN_PASSWORD\s+valueFrom:\s+secretKeyRef:\s+name: (\S+)\s+key: (\S+)");
        reference.Success.Should().BeTrue("the Job reads the target's password from a Secret");
        string secretName = reference.Groups[1].Value;
        string key = reference.Groups[2].Value;

        string? secret = applied.Where(IsA("Secret")).SingleOrDefault(m => m.Contains($"name: {secretName}\n"));
        secret.Should().NotBeNull($"the Secret {secretName} the Job reads must be one EntKube put beside it");
        secret.Should().Contain($"namespace: {jobNamespace}\n");
        secret.Should().Contain($"{key}: {Convert.ToBase64String(Encoding.UTF8.GetBytes(TargetPassword))}");
        secret.Should().Contain($"uid: {JobUid}", "the Secret goes when the Job goes");
        secret.Should().Contain($"name: {job.Groups[1].Value}\n");
    }

    /// <summary>A manifest of the kind given: its own top-level kind, not one it merely refers to.</summary>
    private static Func<string, bool> IsA(string kind) =>
        manifest => Regex.IsMatch(manifest, $"^kind: {kind}\\s*$", RegexOptions.Multiline);

    private static string JobName(string jobManifest) =>
        Regex.Match(jobManifest, @"kind: Job\s+metadata:\s+name: (\S+)").Groups[1].Value;

    private void TargetPasswordIs(string ns, string password) =>
        k8s.Setup(x => x.GetSecretValueAsync("new-mongo-admin-password", "password", ns, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(password);

    private void SourcePasswordIs(string ns, string password) =>
        k8s.Setup(x => x.GetSecretValueAsync("app-mongo-admin-password", "password", ns, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(password);

    // ── The tenant ──

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>
    /// A tenant with a Kubernetes cluster (and a second one), a source MongoDB cluster in the
    /// namespace "databases" with a database "orders", and a target cluster in the namespace given.
    /// </summary>
    private async Task SeedAsync(string targetNamespace, bool sourceIsExternal = false, bool targetOnOtherKubernetesCluster = false)
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        otherClusterId = Guid.NewGuid();
        sourceId = Guid.NewGuid();
        targetId = Guid.NewGuid();
        databaseId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });

        foreach (Guid id in new[] { clusterId, otherClusterId })
        {
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = id, TenantId = tenantId, EnvironmentId = environmentId,
                Name = $"k8s-{id:N}"[..12], ApiServerUrl = "https://k8s.example.com",
            });
        }

        db.MongoClusters.Add(new MongoCluster
        {
            Id = sourceId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "app-mongo", Namespace = "databases",
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running, IsExternal = sourceIsExternal,
        });
        db.MongoClusters.Add(new MongoCluster
        {
            Id = targetId, TenantId = tenantId, KubernetesClusterId = targetOnOtherKubernetesCluster ? otherClusterId : clusterId,
            Name = "new-mongo", Namespace = targetNamespace,
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running,
        });
        db.MongoDatabases.Add(new MongoDatabase
        {
            Id = databaseId, MongoClusterId = sourceId, Name = "orders", Owner = "orders_owner", Status = MongoDatabaseStatus.Ready,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await testDb.SeedKubeconfigAsync(vault, tenantId, otherClusterId, TestKubeconfig.Valid);
    }
}
