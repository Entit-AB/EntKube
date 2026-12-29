using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A restore puts back the data, and leaves the logins alone.
///
/// <para>The story, reproduced on a real replica set (<see cref="MongoLiveTests"/>): a backup is a
/// dump of the whole deployment, so it holds the admin database, and in it every user with the
/// password it had that day. It was put back with <c>mongorestore --drop</c>, which for the admin
/// database means: drop every user, and make the ones in the dump. So after a restore, a database
/// added since the backup had no owner any more, and a database whose password had been rotated
/// since had its old password back. The vault and each database's Secret still held the logins
/// EntKube had handed out, and none of them worked: every app on the cluster was locked out of
/// data that had come back intact.</para>
///
/// <para>The users are EntKube's to keep, in its records and the vault, not the backup's. So every
/// restore of a whole dump now leaves the admin database out: the users on the cluster it lands on
/// stay as they are. That holds for a restore into another cluster too, where the source's admin
/// and automation users would replace the target's own and the operator would lose its agent's
/// login, and for a restore into somebody else's server, whose users are theirs.</para>
/// </summary>
public class MongoRestoreKeepsLoginsTests : IDisposable
{
    private const string LeavesTheUsersAlone = "--nsExclude='admin.*'";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly List<string> applied = [];

    private Guid tenantId, clusterId, mongoId, backupId;

    public MongoRestoreKeepsLoginsTests()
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
    public async Task A_restore_leaves_the_clusters_users_as_they_are()
    {
        await SeedAsync();

        await Mongo().RestoreAsync(tenantId, mongoId, backupId);

        RestoreLine().Should().Contain(LeavesTheUsersAlone, "the users are EntKube's, in its records and the vault");
    }

    [Fact]
    public async Task A_restore_into_somebody_elses_server_leaves_its_users_alone()
    {
        await SeedAsync();

        await Mongo().RestoreToExternalAsync(tenantId, mongoId, backupId, "mongodb://someone:secret@mongo.example.com:27017/");

        RestoreLine().Should().Contain(LeavesTheUsersAlone, "that server's users are its own");
    }

    /// <summary>
    /// The ratchet, over every restore the service can write. A restore of one database
    /// (<c>--nsFrom</c>) never touches the admin database; a restore of a whole dump must say that
    /// it leaves it out.
    /// </summary>
    [Fact]
    public void Every_restore_of_a_whole_dump_leaves_the_admin_database_out()
    {
        string source = File.ReadAllText(Path.Combine(
            ApiDocumentSnapshotTests.RepoRoot(), "src", "EntKube.Web", "Services", "MongoService.cs"));

        // The command lines the Jobs run, not the comments that talk about them.
        List<string> wholeDumpRestores = Regex.Matches(source, @"args: \[\\""mongorestore [^\n]*")
            .Select(m => m.Value)
            .Where(line => !line.Contains("--nsFrom", StringComparison.Ordinal))
            .ToList();

        wholeDumpRestores.Should().HaveCount(4, "restore, restore into another cluster, into an external server, and migrate from one");
        wholeDumpRestores.Should().OnlyContain(line => line.Contains(LeavesTheUsersAlone));
    }

    // ──────── Helpers ────────

    private string RestoreLine() =>
        applied.Single(m => m.Contains("kind: Job") && m.Contains("mongorestore"))
            .Split('\n').Single(line => line.Contains("mongorestore", StringComparison.Ordinal));

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>A tenant with a MongoDB cluster that has a bucket for its backups and one completed backup.</summary>
    private async Task SeedAsync()
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        mongoId = Guid.NewGuid();
        backupId = Guid.NewGuid();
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
        db.MongoBackups.Add(new MongoBackup
        {
            Id = backupId, MongoClusterId = mongoId, Name = "app-mongo-20261220-020000",
            Type = MongoBackupType.OnDemand, Status = MongoBackupStatus.Completed,
            StartedAt = DateTime.UtcNow.AddDays(-2), CompletedAt = DateTime.UtcNow.AddDays(-2).AddMinutes(4),
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "ACCESS_KEY", "test-access-key");
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "SECRET_KEY", "test-secret-key");
    }
}
