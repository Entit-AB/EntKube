using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Cleaning up a MongoDB cluster's backups: the oldest completed backup Jobs beyond the cluster's
/// maximum are removed, and the newest are kept.
///
/// <para>The cleanup worked from the list the page shows: only backups inside the retention window,
/// and only the newest twenty of those. With the default maximum of twenty, that list never held
/// more than the maximum, so nothing was ever removed. With a smaller maximum it removed from the
/// newest twenty and kept every older backup it never saw. When the Jobs could not be listed at
/// all, the empty list read as "nothing to clean up", and the page reported that 0 were removed.</para>
///
/// <para>Now the cleanup reads every backup Job of the cluster, and says so when it cannot read
/// them, as the Postgres cleanup does since #553.</para>
/// </summary>
public class MongoBackupCleanupTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId, mongoId;

    public MongoBackupCleanupTests()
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
    /// Twenty-five completed backups, one a day, and the default maximum of twenty. The five
    /// oldest go and the twenty newest stay.
    /// </summary>
    [Fact]
    public async Task The_oldest_backups_beyond_the_maximum_are_removed_and_the_newest_kept()
    {
        await SeedAsync(maxBackups: 20);
        List<string> names = JobsOnTheCluster(count: 25);
        List<string> deleted = RecordDeletedJobs();

        int removed = await Mongo().CleanupOldBackupsAsync(tenantId, mongoId);

        removed.Should().Be(5);
        deleted.Should().BeEquivalentTo(names.Take(5), "the five oldest are the ones beyond the maximum");
    }

    /// <summary>
    /// With a maximum of three, everything but the three newest goes, including the backups
    /// older than the newest twenty, which the page's list never showed.
    /// </summary>
    [Fact]
    public async Task Backups_older_than_the_newest_twenty_are_removed_too()
    {
        await SeedAsync(maxBackups: 3);
        List<string> names = JobsOnTheCluster(count: 25);
        List<string> deleted = RecordDeletedJobs();

        int removed = await Mongo().CleanupOldBackupsAsync(tenantId, mongoId);

        removed.Should().Be(22);
        deleted.Should().BeEquivalentTo(names.Take(22));
        deleted.Should().NotContain(names.Skip(22), "the three newest are kept");
    }

    /// <summary>
    /// When the cluster's Jobs cannot be listed, nothing is known about its backups. The cleanup
    /// says so, instead of reporting that nothing needed removing.
    /// </summary>
    [Fact]
    public async Task When_the_backups_cannot_be_listed_it_says_so_and_removes_nothing()
    {
        await SeedAsync(maxBackups: 20);
        k8s.Setup(x => x.GetJsonAsync("jobs", "databases", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the server is currently unable to handle the request"));
        List<string> deleted = RecordDeletedJobs();

        Func<Task> cleanup = () => Mongo().CleanupOldBackupsAsync(tenantId, mongoId);

        string message = (await cleanup.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("could not be listed").And.Contain("unable to handle the request");
        deleted.Should().BeEmpty();
    }

    // ──────── Helpers ────────

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>
    /// That many completed on-demand backup Jobs of the cluster, one a day, the oldest first, all
    /// inside the retention window. Returns their names, oldest first.
    /// </summary>
    private List<string> JobsOnTheCluster(int count)
    {
        DateTime newest = DateTime.UtcNow.AddHours(-1);
        List<string> names = [];
        List<string> items = [];

        for (int age = count - 1; age >= 0; age--)
        {
            DateTime started = newest.AddDays(-age);
            string name = $"app-mongo-{started:yyyyMMdd-HHmmss}";
            names.Add(name);
            items.Add($$$"""
                {"metadata":{"name":"{{{name}}}","labels":{"entkube.io/mongo-cluster":"app-mongo","entkube.io/backup-type":"on-demand"}},
                 "status":{"startTime":"{{{started:O}}}","completionTime":"{{{started.AddMinutes(4):O}}}","succeeded":1}}
                """);
        }

        k8s.Setup(x => x.GetJsonAsync("jobs", "databases", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($$"""{"items":[{{string.Join(",", items)}}]}""");

        return names;
    }

    /// <summary>The names of the Jobs the cleanup deletes.</summary>
    private List<string> RecordDeletedJobs()
    {
        List<string> deleted = [];
        k8s.Setup(x => x.DeleteManifestAsync("Job", It.IsAny<string>(), "databases", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, CancellationToken>((_, name, _, _, _) => deleted.Add(name))
            .Returns(Task.CompletedTask);

        return deleted;
    }

    /// <summary>A tenant with a Kubernetes cluster, its kubeconfig in the vault, and a MongoDB cluster on it.</summary>
    private async Task SeedAsync(int maxBackups)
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
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running,
            RetentionDays = 30, MaxBackups = maxBackups,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
