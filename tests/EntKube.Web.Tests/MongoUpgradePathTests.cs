using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A MongoDB cluster's version moves forward one release at a time, and never back.
///
/// <para>The story: the page's "Upgrade" takes the version as free text and the service wrote it
/// into the cluster as given. A MongoDB binary will not start on data files whose feature
/// compatibility version is newer than it knows, and a release cannot start on data two releases
/// old. So asking for an older release, or for one that skips a release, rolled the replica set's
/// members onto a binary that could not open their data. Reproduced on a real replica set
/// (<see cref="MongoLiveTests"/>): see the test there for what was left.</para>
///
/// <para>Now the version is read first, and nothing changes unless it is the release the cluster
/// runs (a patch either way), or the next one.</para>
/// </summary>
public class MongoUpgradePathTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly List<string> applied = [];

    private Guid tenantId, clusterId, mongoId;

    public MongoUpgradePathTests()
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

    [Theory]
    [InlineData("8.0.12", "7.0.14", "older")]
    [InlineData("8.2.9", "8.0.12", "older")]
    [InlineData("6.0.19", "8.0.12", "7.0")]
    [InlineData("8.0.12", "latest", "version such as")]
    public async Task A_version_the_data_cannot_be_opened_with_is_refused_before_anything_changes(
        string running, string asked, string said)
    {
        await SeedAsync(running);

        Func<Task> upgrade = () => Mongo().UpgradeClusterAsync(tenantId, mongoId, asked);

        (await upgrade.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(said);
        applied.Should().BeEmpty("nothing reaches the cluster");

        MongoCluster stored = await db.MongoClusters.AsNoTracking().SingleAsync(c => c.Id == mongoId);
        stored.MongoVersion.Should().Be(running);
        stored.Status.Should().Be(MongoClusterStatus.Running);
    }

    [Theory]
    [InlineData("7.0.14", "8.0.12")]
    [InlineData("8.0.12", "8.2.9")]
    [InlineData("8.0.12", "8.0.15")]
    [InlineData("8.0.12", "8.0.10")]
    public async Task The_next_release_or_a_patch_either_way_goes_ahead(string running, string asked)
    {
        await SeedAsync(running);

        await Mongo().UpgradeClusterAsync(tenantId, mongoId, asked);

        applied.Should().Contain(m => m.Contains($"version: \"{asked}\"") || m.Contains($"version: {asked}"));
        (await db.MongoClusters.AsNoTracking().SingleAsync(c => c.Id == mongoId)).MongoVersion.Should().Be(asked);
    }

    // ──────── Helpers ────────

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    private async Task SeedAsync(string version)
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
            MongoVersion = version, StorageSize = "10Gi", Status = MongoClusterStatus.Running,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
