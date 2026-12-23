using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A user made on the Users tab cannot take a name that belongs to someone else on the cluster.
///
/// <para>EntKube's own metrics exporter signs in as <c>{cluster}-exporter</c> with the role
/// <c>entkube-exporter</c>, which can only read cluster health. A user named <c>exporter</c> got
/// the role name <c>entkube-exporter</c> too, and creating it rewrote the exporter's role with the
/// user's index rights — write, for a writer — while deleting it took the exporter's role away. A
/// user named after the exporter itself took over its account. And Elasticsearch's own reserved
/// users, <c>elastic</c> among them, were only refused by Elasticsearch, after the user was recorded.</para>
/// </summary>
public class ElasticsearchReservedUsernameTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ElasticsearchService sut;

    /// <summary>Every manifest applied to the cluster, in order.</summary>
    private readonly List<string> applied = [];

    public ElasticsearchReservedUsernameTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string manifest, string _, CancellationToken _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.GetJsonAsync(It.IsRegex("^job/"), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""{"status":{"succeeded":1}}""");
        k8s.Setup(x => x.GetPodLogsAsync(It.IsRegex("^job/"), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("");

        sut = new ElasticsearchService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault,
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
            TestServices.NewGate(),
            NullLogger<ElasticsearchService>.Instance)
        {
            JobPollInterval = TimeSpan.Zero,
            JobPollAttempts = 3,
        };
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A tenant with a reachable Kubernetes cluster, an Elasticsearch cluster on it, and one user.</summary>
    private async Task<(Guid TenantId, Guid ClusterId)> SeedAsync()
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), k8sId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "shop", Slug = $"shop-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = k8sId, TenantId = tenantId, EnvironmentId = envId, Name = "prod", ApiServerUrl = "https://prod.example",
        });
        await db.SaveChangesAsync();

        ElasticsearchCluster cluster = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = k8sId,
            Name = "search", Namespace = "search", Status = ElasticsearchClusterStatus.Running,
        };
        ElasticsearchUser user = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = cluster.Id,
            Username = "orders", IndexPattern = "orders-*",
        };
        db.ElasticsearchClusters.Add(cluster);
        db.ElasticsearchUsers.Add(user);
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);

        return (tenantId, cluster.Id);
    }

    [Theory]
    [InlineData("exporter")]
    [InlineData("search-exporter")]
    [InlineData("elastic")]
    [InlineData("kibana")]
    public async Task A_name_that_is_someone_elses_on_the_cluster_is_refused_before_anything_is_applied(string username)
    {
        (Guid tenantId, Guid clusterId) = await SeedAsync();

        Func<Task> create = () => sut.CreateUserAsync(tenantId, clusterId, username, "orders-*", ElasticsearchAccess.Writer);

        (await create.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(username);

        applied.Should().BeEmpty();
        await using ApplicationDbContext read = testDb.CreateContext();
        (await read.ElasticsearchUsers.CountAsync(u => u.Username == username)).Should().Be(0);
    }

    /// <summary>A name merely like the exporter's is anyone's to take: the cluster here is "search".</summary>
    [Theory]
    [InlineData("exporters")]
    [InlineData("logs-exporter")]
    public async Task A_name_that_only_resembles_one_is_taken(string username)
    {
        (Guid tenantId, Guid clusterId) = await SeedAsync();

        ElasticsearchUser made = await sut.CreateUserAsync(tenantId, clusterId, username, "orders-*", ElasticsearchAccess.Writer);

        made.Username.Should().Be(username);
        applied.Should().Contain(m => m.Contains($"_security/user/{username}"));
    }
}
