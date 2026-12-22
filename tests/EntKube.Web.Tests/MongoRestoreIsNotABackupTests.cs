using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A restore of a MongoDB cluster from one of its backups is not itself a backup.
///
/// <para>The restore recorded itself among the cluster's backups, as an on-demand backup named
/// <c>{cluster}-restore-{time}</c>, Running. Nothing ever finished that record, since the backup
/// list leaves restore Jobs out, so after 25 hours the stale check marked it Completed. From then
/// on the page listed it, and offered it for a restore, as a backup with no archive behind it.</para>
///
/// <para>Now a restore adds nothing to the cluster's backups.</para>
/// </summary>
public class MongoRestoreIsNotABackupTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly List<string> applied = [];

    private Guid tenantId, clusterId, mongoId;

    public MongoRestoreIsNotABackupTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((manifest, _, _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_restore_runs_its_Job_and_adds_nothing_to_the_backups()
    {
        await SeedAsync();
        MongoBackup taken = new()
        {
            Id = Guid.NewGuid(), MongoClusterId = mongoId, Name = "app-mongo-20261220-020000",
            Type = MongoBackupType.OnDemand, Status = MongoBackupStatus.Completed,
            StartedAt = DateTime.UtcNow.AddDays(-2), CompletedAt = DateTime.UtcNow.AddDays(-2).AddMinutes(4),
        };
        db.MongoBackups.Add(taken);
        await db.SaveChangesAsync();

        await Mongo().RestoreAsync(tenantId, mongoId, taken.Id);

        applied.Should().ContainSingle(m => m.Contains("kind: Job") && m.Contains("mongorestore"));
        (await db.MongoBackups.AsNoTracking().Where(b => b.MongoClusterId == mongoId).Select(b => b.Name).ToListAsync())
            .Should().Equal(["app-mongo-20261220-020000"], "the cluster's backups are what they were before the restore");
    }

    // ──────── Helpers ────────

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>A tenant with a Kubernetes cluster and a MongoDB cluster on it with a bucket for its backups.</summary>
    private async Task SeedAsync()
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        mongoId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();
        Guid storageLinkId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.StorageLinks.Add(new StorageLink
        {
            Id = storageLinkId, TenantId = tenantId, EnvironmentId = environmentId, Provider = StorageProvider.CleuraS3,
            Name = "Backups", Endpoint = "https://s3.example.com", BucketName = "mongo-backups", Region = "Kna1",
        });
        db.MongoClusters.Add(new MongoCluster
        {
            Id = mongoId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "app-mongo", Namespace = "databases",
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running, StorageLinkId = storageLinkId,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "ACCESS_KEY", "test-access-key");
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "SECRET_KEY", "test-secret-key");
    }
}
