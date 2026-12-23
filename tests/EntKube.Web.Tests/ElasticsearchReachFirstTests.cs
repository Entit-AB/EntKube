using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Creating or deleting an Elasticsearch cluster asks for a way into its Kubernetes cluster before
/// it changes anything.
///
/// <para>Create used to record the cluster first and ask after. A Kubernetes cluster EntKube had no
/// kubeconfig for — or another tenant's, which answers the same — left a "Failed" cluster behind that
/// held its name against every retry, and that could not be deleted either, because deleting needs
/// the same way in.</para>
///
/// <para>Delete used to take the apps' bindings away first and ask after. A cluster it could not
/// reach was left standing, marked Failed, with its apps unbound from it in EntKube while their
/// users and data were still there.</para>
/// </summary>
public class ElasticsearchReachFirstTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ElasticsearchService sut;

    public ElasticsearchReachFirstTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.DeleteManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        sut = new ElasticsearchService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault,
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
            TestServices.NewGate(),
            NullLogger<ElasticsearchService>.Instance);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A tenant with one Kubernetes cluster, which EntKube can reach only <paramref name="withKubeconfig"/>.</summary>
    private async Task<(Guid TenantId, Guid KubernetesClusterId, Guid EnvironmentId)> SeedTenantAsync(string label, bool withKubeconfig)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), k8sId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = k8sId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-k8s", ApiServerUrl = $"https://{label}.example",
        });
        await db.SaveChangesAsync();

        if (withKubeconfig)
        {
            await vault.InitializeVaultAsync(tenantId);
            await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);
        }

        return (tenantId, k8sId, envId);
    }

    private static ElasticsearchCluster NewCluster(Guid tenantId, Guid k8sId) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = k8sId,
        Name = "search", Namespace = "search",
    };

    private async Task<int> ClustersAsync(Guid tenantId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.ElasticsearchClusters.CountAsync(c => c.TenantId == tenantId);
    }

    [Fact]
    public async Task Create_on_a_cluster_with_no_kubeconfig_leaves_nothing_and_the_name_stays_free()
    {
        (Guid tenantId, Guid k8sId, _) = await SeedTenantAsync("shop", withKubeconfig: false);

        Func<Task> create = () => sut.CreateClusterAsync(tenantId, NewCluster(tenantId, k8sId), acknowledgeCapacity: true);

        (await create.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("kubeconfig");
        (await ClustersAsync(tenantId)).Should().Be(0);
        k8s.Verify(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Once EntKube has a way in, the same name is free to take.
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);

        ElasticsearchCluster made = await sut.CreateClusterAsync(tenantId, NewCluster(tenantId, k8sId), acknowledgeCapacity: true);

        made.Status.Should().Be(ElasticsearchClusterStatus.Creating);
        made.LastError.Should().BeNull();
    }

    [Fact]
    public async Task Create_on_another_tenants_cluster_leaves_nothing_on_either_side()
    {
        (Guid tenantId, _, _) = await SeedTenantAsync("shop", withKubeconfig: true);
        (Guid strangerId, Guid strangersK8s, _) = await SeedTenantAsync("theirs", withKubeconfig: true);

        Func<Task> create = () => sut.CreateClusterAsync(tenantId, NewCluster(tenantId, strangersK8s), acknowledgeCapacity: true);

        await create.Should().ThrowAsync<InvalidOperationException>();
        (await ClustersAsync(tenantId)).Should().Be(0);
        (await ClustersAsync(strangerId)).Should().Be(0);
        k8s.Verify(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A cluster that cannot be reached is not touched at all: it keeps its status, and its apps stay
    /// bound to it, since their users and their data are all still there.
    /// </summary>
    [Fact]
    public async Task Delete_of_a_cluster_with_no_kubeconfig_changes_nothing()
    {
        (Guid tenantId, Guid k8sId, Guid envId) = await SeedTenantAsync("shop", withKubeconfig: false);

        ElasticsearchCluster cluster = NewCluster(tenantId, k8sId);
        cluster.Status = ElasticsearchClusterStatus.Running;
        db.ElasticsearchClusters.Add(cluster);

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Acme" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        Data.App app = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = "orders" };
        db.Apps.Add(app);
        await db.SaveChangesAsync();

        AppDeployment deployment = new()
        {
            Id = Guid.NewGuid(), AppId = app.Id, ClusterId = k8sId, EnvironmentId = envId,
            Name = "prod", Namespace = "orders",
        };
        ElasticsearchUser user = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = cluster.Id,
            Username = "orders", IndexPattern = "orders-*",
        };
        db.AppDeployments.Add(deployment);
        db.ElasticsearchUsers.Add(user);
        await db.SaveChangesAsync();

        db.ElasticsearchBindings.Add(new ElasticsearchBinding
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = cluster.Id,
            AppDeploymentId = deployment.Id, ElasticsearchUserId = user.Id, KubernetesSecretName = "elasticsearch",
        });
        await db.SaveChangesAsync();

        Func<Task> delete = () => sut.DeleteClusterAsync(tenantId, cluster.Id);

        (await delete.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("kubeconfig");

        await using ApplicationDbContext read = testDb.CreateContext();
        ElasticsearchCluster stored = await read.ElasticsearchClusters.SingleAsync(c => c.Id == cluster.Id);
        stored.Status.Should().Be(ElasticsearchClusterStatus.Running);
        stored.LastError.Should().BeNull();
        (await read.ElasticsearchBindings.CountAsync(b => b.ElasticsearchClusterId == cluster.Id)).Should().Be(1);
    }
}
