using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Deleting an Elasticsearch user takes it off the cluster, or keeps it.
///
/// <para>The delete runs a Job that removes the user and its role. Its result was never read, and
/// any failure on the way was swallowed: the user's password Secret was deleted and the user
/// forgotten whatever happened. A Job that failed, or was still waiting for a starting cluster,
/// left the user on Elasticsearch with its role and its rights, and nothing in EntKube to show it
/// or take it away.</para>
/// </summary>
public class ElasticsearchUserDeleteTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ElasticsearchService sut;

    /// <summary>Every object deleted from the cluster, as "kind/name".</summary>
    private readonly List<string> deleted = [];

    public ElasticsearchUserDeleteTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.DeleteManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string kind, string name, string _, string _, CancellationToken _) => deleted.Add($"{kind}/{name}"))
            .Returns(Task.CompletedTask);
        k8s.Setup(x => x.GetPodLogsAsync(It.IsRegex("^job/"), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("DELETE /_security/user/orders -> HTTP 503");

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
            Username = "orders", IndexPattern = "orders-*",
        };
        db.ElasticsearchClusters.Add(cluster);
        db.ElasticsearchUsers.Add(user);
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);

        return (tenantId, user.Id);
    }

    /// <summary>What the delete Job reports when it is asked about.</summary>
    private void DeleteJobReports(string statusJson)
        => k8s.Setup(x => x.GetJsonAsync(It.IsRegex("^job/"), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(statusJson);

    private async Task<ElasticsearchUser?> StoredAsync(Guid userId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.ElasticsearchUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId);
    }

    [Fact]
    public async Task A_delete_Job_that_fails_keeps_the_user_and_its_password_Secret()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        DeleteJobReports("""{"status":{"failed":1}}""");

        Func<Task> delete = () => sut.DeleteUserAsync(tenantId, userId);

        (await delete.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kept").And.Contain("HTTP 503");

        (await StoredAsync(userId)).Should().NotBeNull();
        deleted.Should().NotContain("secret/es-user-orders");
    }

    [Fact]
    public async Task A_delete_Job_still_running_keeps_the_user_for_another_try()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        DeleteJobReports("""{"status":{"active":1}}""");

        Func<Task> delete = () => sut.DeleteUserAsync(tenantId, userId);

        (await delete.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("kept");

        (await StoredAsync(userId)).Should().NotBeNull();
        deleted.Should().NotContain("secret/es-user-orders");
    }

    [Fact]
    public async Task A_delete_whose_manifest_cannot_be_applied_keeps_the_user()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the server is currently unable to handle the request"));

        Func<Task> delete = () => sut.DeleteUserAsync(tenantId, userId);

        (await delete.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("kept");

        (await StoredAsync(userId)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_delete_Job_that_succeeds_removes_the_user_and_its_password_Secret()
    {
        (Guid tenantId, Guid userId) = await SeedAsync();
        DeleteJobReports("""{"status":{"succeeded":1}}""");

        await sut.DeleteUserAsync(tenantId, userId);

        (await StoredAsync(userId)).Should().BeNull();
        deleted.Should().Contain("secret/es-user-orders");
    }
}
