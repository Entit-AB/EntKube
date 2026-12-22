using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The backups of a MongoDB cluster, for a caller without the page: what the cluster's backup Jobs
/// say, and what EntKube has recorded of Jobs Kubernetes has since removed.
///
/// <para>The page learns of backups by reading the cluster's Jobs whenever the cluster is opened. It
/// records the ones it finds, and on the same visit removes backups past the retention window,
/// archives and all. A list for the API reads and records the same way, but removes nothing:
/// a read deletes no backup. And it says so when the cluster cannot be read, instead of answering
/// with what happened to be recorded.</para>
/// </summary>
public class MongoListBackupsTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId, mongoId;

    public MongoListBackupsTests()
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

    /// <summary>
    /// A scheduled Job that just finished is recorded and listed as completed; a backup whose Job
    /// Kubernetes already removed is still listed from the record; the newest comes first.
    /// </summary>
    [Fact]
    public async Task The_clusters_Jobs_are_recorded_and_listed_with_what_was_recorded_before_newest_first()
    {
        await SeedAsync();
        DateTime now = DateTime.UtcNow;
        await RecordAsync("app-mongo-20261201-020000", MongoBackupStatus.Completed, now.AddDays(-20));
        JobsOnTheCluster($$$"""
            {"metadata":{"name":"app-mongo-scheduled-backup-29437560","labels":{"entkube.io/mongo-cluster":"app-mongo"},
              "ownerReferences":[{"kind":"CronJob","name":"app-mongo-scheduled-backup"}]},
             "status":{"startTime":"{{{now.AddHours(-2):O}}}","completionTime":"{{{now.AddHours(-2).AddMinutes(5):O}}}","succeeded":1}}
            """);

        List<MongoBackup> listed = await Mongo().ListBackupsAsync(tenantId, mongoId);

        listed.Select(b => b.Name).Should().Equal("app-mongo-scheduled-backup-29437560", "app-mongo-20261201-020000");
        MongoBackup scheduled = listed[0];
        scheduled.Id.Should().NotBe(Guid.Empty, "a listed backup is a recorded one, which a restore can name");
        scheduled.Type.Should().Be(MongoBackupType.Scheduled);
        scheduled.Status.Should().Be(MongoBackupStatus.Completed);
        (await db.MongoBackups.AsNoTracking().CountAsync(b => b.MongoClusterId == mongoId)).Should().Be(2);
    }

    /// <summary>
    /// A backup older than the retention window is listed, and nothing is deleted: not its record,
    /// and no Job is started to remove its archive. Expiry belongs to the page's visit, not to a read.
    /// </summary>
    [Fact]
    public async Task A_read_deletes_nothing_however_old()
    {
        await SeedAsync(retentionDays: 7);
        await RecordAsync("app-mongo-20260101-020000", MongoBackupStatus.Completed, DateTime.UtcNow.AddDays(-300));
        JobsOnTheCluster();

        List<MongoBackup> listed = await Mongo().ListBackupsAsync(tenantId, mongoId);

        listed.Should().ContainSingle(b => b.Name == "app-mongo-20260101-020000");
        (await db.MongoBackups.AsNoTracking().CountAsync(b => b.MongoClusterId == mongoId)).Should().Be(1);
        k8s.Verify(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "a read starts no Job, and certainly not one that removes archives");
    }

    /// <summary>
    /// When the Jobs cannot be read, the list is not what was recorded: a Running backup there may
    /// long since have failed. The caller is told why instead.
    /// </summary>
    [Fact]
    public async Task When_the_cluster_cannot_be_read_it_says_why()
    {
        await SeedAsync();
        await RecordAsync("app-mongo-20261221-020000", MongoBackupStatus.Running, DateTime.UtcNow.AddHours(-30));
        k8s.Setup(x => x.GetJsonAsync("jobs", "databases", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the server is currently unable to handle the request"));

        Func<Task> list = () => Mongo().ListBackupsAsync(tenantId, mongoId);

        (await list.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("could not be read").And.Contain("unable to handle the request");
    }

    // ──────── Helpers ────────

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    private void JobsOnTheCluster(params string[] jobs) =>
        k8s.Setup(x => x.GetJsonAsync("jobs", "databases", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($$"""{"items":[{{string.Join(",", jobs)}}]}""");

    private async Task RecordAsync(string name, MongoBackupStatus status, DateTime startedAt)
    {
        db.MongoBackups.Add(new MongoBackup
        {
            Id = Guid.NewGuid(), MongoClusterId = mongoId, Name = name, Type = MongoBackupType.OnDemand,
            Status = status, StartedAt = startedAt,
            CompletedAt = status == MongoBackupStatus.Running ? null : startedAt.AddMinutes(4),
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A tenant with a Kubernetes cluster, its kubeconfig in the vault, and a MongoDB cluster on it.</summary>
    private async Task SeedAsync(int retentionDays = 30)
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        mongoId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.MongoClusters.Add(new MongoCluster
        {
            Id = mongoId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "app-mongo", Namespace = "databases",
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running, RetentionDays = retentionDays,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
