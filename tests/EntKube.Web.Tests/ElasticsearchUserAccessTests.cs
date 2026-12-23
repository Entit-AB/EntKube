using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A change to an Elasticsearch user's access is shown as made only once Elasticsearch has it.
///
/// <para>The change used to be stored first and applied after. When the apply failed, EntKube showed
/// the new access while the cluster still granted the old — which matters most when the change was
/// meant to narrow it: the page said an app could only read, and Elasticsearch still let it write.</para>
/// </summary>
public class ElasticsearchUserAccessTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ElasticsearchService sut;

    /// <summary>Every manifest applied to the cluster, in order.</summary>
    private readonly List<string> applied = [];

    public ElasticsearchUserAccessTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string manifest, string _, CancellationToken _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.GetPodLogsAsync(It.IsRegex("^job/"), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("PUT /_security/role/entkube-orders -> HTTP 503");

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
    private async Task<(Guid TenantId, Guid UserId)> SeedAsync()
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
            Username = "orders", IndexPattern = "orders-*", Access = ElasticsearchAccess.Writer,
            LastAppliedAt = DateTime.UtcNow.AddDays(-1),
        };
        db.ElasticsearchClusters.Add(cluster);
        db.ElasticsearchUsers.Add(user);
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);

        return (tenantId, user.Id);
    }

    /// <summary>What the apply Job reports when it is asked about.</summary>
    private void ApplyJobReports(string statusJson)
        => k8s.Setup(x => x.GetJsonAsync(It.IsRegex("^job/"), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(statusJson);

    private async Task<ElasticsearchUser?> StoredAsync(Guid userId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.ElasticsearchUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId);
    }

    /// <summary>
    /// Narrowing a writer to a reader that does not reach Elasticsearch leaves it a writer — and
    /// EntKube says so, rather than showing a reader the cluster still lets write.
    /// </summary>
    [Fact]
    public async Task A_change_whose_Job_fails_keeps_the_access_the_cluster_still_grants()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        ApplyJobReports("""{"status":{"failed":1}}""");

        Func<Task> change = () => sut.UpdateUserAccessAsync(
            tenantId, userId, "orders-public-*", ElasticsearchAccess.Viewer, ElasticsearchKibanaAccess.Read);

        (await change.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("HTTP 503").And.Contain("still");

        ElasticsearchUser stored = (await StoredAsync(userId))!;
        stored.Access.Should().Be(ElasticsearchAccess.Writer);
        stored.IndexPattern.Should().Be("orders-*");
        stored.KibanaAccess.Should().Be(ElasticsearchKibanaAccess.None);
        stored.LastError.Should().Contain("HTTP 503");
    }

    [Fact]
    public async Task A_change_that_cannot_be_applied_at_all_keeps_the_old_access()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the server is currently unable to handle the request"));

        Func<Task> change = () => sut.UpdateUserAccessAsync(
            tenantId, userId, "orders-public-*", ElasticsearchAccess.Viewer, ElasticsearchKibanaAccess.None);

        await change.Should().ThrowAsync<InvalidOperationException>();

        ElasticsearchUser stored = (await StoredAsync(userId))!;
        stored.Access.Should().Be(ElasticsearchAccess.Writer);
        stored.IndexPattern.Should().Be("orders-*");
    }

    /// <summary>
    /// A Job still waiting for a starting cluster will apply the new role when it runs, so the new
    /// access is what is coming: it is stored, with what is still pending.
    /// </summary>
    [Fact]
    public async Task A_change_whose_Job_is_still_running_is_stored_as_pending()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        ApplyJobReports("""{"status":{"active":1}}""");

        Func<Task> change = () => sut.UpdateUserAccessAsync(
            tenantId, userId, "orders-public-*", ElasticsearchAccess.Viewer, ElasticsearchKibanaAccess.None);

        await change.Should().ThrowAsync<InvalidOperationException>();

        ElasticsearchUser stored = (await StoredAsync(userId))!;
        stored.Access.Should().Be(ElasticsearchAccess.Viewer);
        stored.LastError.Should().Contain("still running");
    }

    [Fact]
    public async Task A_change_that_Elasticsearch_takes_is_stored()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        ApplyJobReports("""{"status":{"succeeded":1}}""");

        await sut.UpdateUserAccessAsync(
            tenantId, userId, "orders-public-*", ElasticsearchAccess.Viewer, ElasticsearchKibanaAccess.None);

        ElasticsearchUser stored = (await StoredAsync(userId))!;
        stored.Access.Should().Be(ElasticsearchAccess.Viewer);
        stored.IndexPattern.Should().Be("orders-public-*");
        stored.LastError.Should().BeNull();
        applied.Should().Contain(m => m.Contains("orders-public-*"), "the role Elasticsearch is given is the new one");
    }
}
