using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Setting a MongoDB cluster's backup settings through the API, all the way to the cluster.
///
/// <para>The service takes the whole set, as the page always sends it, and a missing schedule there
/// means "no schedule": it stores none and deletes the CronJob. An agent sends only what it wants to
/// change. So the API passes on the stored schedule when none was sent. Otherwise a request that only
/// lowered the number of backups kept would quietly stop every scheduled backup.</para>
///
/// <para><see cref="MongoApiTests"/> cannot see this: none of its Kubernetes clusters has a
/// kubeconfig, so a cluster with a schedule and a bucket never gets past the API's checks there.
/// Here the cluster has one, and Kubernetes is a mock that accepts what it is sent.</para>
/// </summary>
public sealed class MongoBackupSettingsThroughTheApiTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();
    private readonly List<string> applied = [];

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid mongoClusterId = Guid.NewGuid();

    public MongoBackupSettingsThroughTheApiTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        fleet.Setup(f => f.GetClustersAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((manifest, _, _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.DeleteManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// An agent lowers the number of backups kept and says nothing else. The limit changes; the
    /// nightly schedule and the retention stay, in EntKube's record and in the CronJob applied.
    /// </summary>
    [Fact]
    public async Task A_change_of_the_limit_alone_keeps_the_schedule_firing()
    {
        await SeedAsync();

        MongoChange<MongoClusterView> set = await Api().SetBackupSettingsAsync(
            tenantId, mongoClusterId, schedule: null, retentionDays: null, maxBackups: 5);

        set.Outcome.Should().Be(MongoOutcome.Done, set.Refusal);

        MongoCluster stored = await db.MongoClusters.AsNoTracking().SingleAsync(c => c.Id == mongoClusterId);
        stored.MaxBackups.Should().Be(5);
        stored.BackupSchedule.Should().Be("0 2 * * *", "a schedule that was not sent stays as it was");
        stored.RetentionDays.Should().Be(30);

        applied.Should().ContainSingle(m => m.Contains("kind: CronJob") && m.Contains("schedule: \"0 2 * * *\""));
        k8s.Verify(x => x.DeleteManifestAsync("cronjob", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never, "the CronJob keeps running");
    }

    /// <summary>An empty schedule is how a caller stops scheduled backups: the CronJob goes too.</summary>
    [Fact]
    public async Task An_empty_schedule_stops_scheduled_backups()
    {
        await SeedAsync();

        MongoChange<MongoClusterView> set = await Api().SetBackupSettingsAsync(
            tenantId, mongoClusterId, schedule: "", retentionDays: null, maxBackups: null);

        set.Outcome.Should().Be(MongoOutcome.Done, set.Refusal);
        (await db.MongoClusters.AsNoTracking().SingleAsync(c => c.Id == mongoClusterId)).BackupSchedule.Should().BeNull();
        k8s.Verify(x => x.DeleteManifestAsync("cronjob", "orders-scheduled-backup", "databases", It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Helpers ──

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new CatalogApi(testDb.Factory),
        new DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    private MongoOperationsApi Api() => new MongoOperationsApi(
        testDb.Factory, Mongo(), new ClusterClientFactory(testDb.Factory, k8s.Object), fleet.Object,
        new CatalogApi(testDb.Factory), new DataServicesApi(testDb.Factory), new DeliveryApi(testDb.Factory));

    /// <summary>
    /// A cluster that backs up to its bucket every night at two and keeps thirty days, on a
    /// Kubernetes cluster EntKube can reach, with the bucket's keys in the vault.
    /// </summary>
    private async Task SeedAsync()
    {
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
        await db.SaveChangesAsync();

        db.MongoClusters.Add(new MongoCluster
        {
            Id = mongoClusterId, TenantId = tenantId, KubernetesClusterId = clusterId,
            Name = "orders", Namespace = "databases", MongoVersion = "8.0.12", Members = 3, StorageSize = "10Gi",
            StorageLinkId = storageLinkId, BackupSchedule = "0 2 * * *", RetentionDays = 30, MaxBackups = 20,
            Status = MongoClusterStatus.Running,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "ACCESS_KEY", "test-access-key");
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "SECRET_KEY", "test-secret-key");
    }
}
