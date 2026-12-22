using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Backing up a MongoDB cluster now: a Job dumps the cluster and uploads the archive to its bucket,
/// and EntKube records the backup.
///
/// <para>The record was written first, as Running, before the cluster was reached. When the
/// kubeconfig was missing, or the cluster refused the Job, the call failed but the record stayed.
/// Nothing ever finished it, so after 25 hours the stale check marked it Completed, and the page
/// offered a backup with no archive behind it for a restore.</para>
///
/// <para>Now the backup is recorded only once its Job is on the cluster.</para>
/// </summary>
public class MongoBackupNowTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId, mongoId;

    public MongoBackupNowTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_backup_whose_Job_reached_the_cluster_is_recorded_as_running()
    {
        await SeedAsync(withKubeconfig: true);
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);

        MongoBackup backup = await Mongo().BackupAsync(tenantId, mongoId);

        backup.Status.Should().Be(MongoBackupStatus.Running);
        (await RecordedAsync()).Should().ContainSingle(b => b.Name == backup.Name);
        k8s.Verify(x => x.ApplyManifestAsync(
            It.Is<string>(m => m.Contains("kind: Job") && m.Contains($"name: {backup.Name}")),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_cluster_without_a_kubeconfig_leaves_no_backup_behind()
    {
        await SeedAsync(withKubeconfig: false);

        Func<Task> backUp = () => Mongo().BackupAsync(tenantId, mongoId);

        await backUp.Should().ThrowAsync<Exception>();
        (await RecordedAsync()).Should().BeEmpty("no Job ran, so there is no backup to record");
    }

    [Fact]
    public async Task A_Job_the_cluster_refuses_leaves_no_backup_behind()
    {
        await SeedAsync(withKubeconfig: true);
        k8s.Setup(x => x.ApplyManifestAsync(It.Is<string>(m => m.Contains("kind: Job")), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("jobs.batch is forbidden"));
        k8s.Setup(x => x.ApplyManifestAsync(It.Is<string>(m => !m.Contains("kind: Job")), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);

        Func<Task> backUp = () => Mongo().BackupAsync(tenantId, mongoId);

        (await backUp.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("forbidden");
        (await RecordedAsync()).Should().BeEmpty("the Job never started, so there is no backup to record");
    }

    /// <summary>
    /// The page records every backup Job it finds on the cluster. If it lists the new Job between
    /// the moment it is applied and the moment it is recorded here, the backup is already recorded
    /// when this call comes to record it. The backup is running all the same, so the call answers
    /// with that record instead of failing on the duplicate name.
    /// </summary>
    [Fact]
    public async Task A_backup_the_page_recorded_first_is_answered_not_failed()
    {
        await SeedAsync(withKubeconfig: true);
        k8s.Setup(x => x.ApplyManifestAsync(It.Is<string>(m => !m.Contains("kind: Job")), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.ApplyManifestAsync(It.Is<string>(m => m.Contains("kind: Job")), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>(async (manifest, _, _) =>
            {
                // The page lists the Job and records it, as PersistMongoBackupsAsync does.
                string jobName = manifest.Split('\n').First(l => l.TrimStart().StartsWith("name: ")).Split(": ")[1].Trim();
                using ApplicationDbContext page = testDb.CreateContext();
                page.MongoBackups.Add(new MongoBackup
                {
                    Id = Guid.NewGuid(), MongoClusterId = mongoId, Name = jobName,
                    Type = MongoBackupType.OnDemand, Status = MongoBackupStatus.Running,
                });
                await page.SaveChangesAsync();

                return string.Empty;
            });

        MongoBackup backup = await Mongo().BackupAsync(tenantId, mongoId);

        List<MongoBackup> recorded = await RecordedAsync();
        recorded.Should().ContainSingle();
        backup.Id.Should().Be(recorded[0].Id, "the answer is the backup as recorded");
        backup.Status.Should().Be(MongoBackupStatus.Running);
    }

    // ──────── Helpers ────────

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    private async Task<List<MongoBackup>> RecordedAsync() =>
        await db.MongoBackups.AsNoTracking().Where(b => b.MongoClusterId == mongoId).ToListAsync();

    /// <summary>
    /// A tenant with a Kubernetes cluster and a MongoDB cluster on it that has a bucket for its
    /// backups, with the bucket's keys in the vault. The kubeconfig is there only when asked for.
    /// </summary>
    private async Task SeedAsync(bool withKubeconfig)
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
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "ACCESS_KEY", "test-access-key");
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "SECRET_KEY", "test-secret-key");

        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }
    }
}
