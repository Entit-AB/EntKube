using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Creating a Redis cluster asks for a way into the Kubernetes cluster before it writes anything.
///
/// <para>It used to record the Redis first, as "Creating", and only then ask. A cluster with no
/// stored kubeconfig — or another tenant's cluster, which answers the same — turned the record into
/// "Failed" and kept it: holding the name against every retry ("already exists"), and impossible to
/// delete, because deleting needs the same way in. The stranger's case also left a row of this
/// tenant's pointing at someone else's cluster.</para>
///
/// <para>Asked first, a cluster that cannot be reached leaves nothing behind, and says why.</para>
/// </summary>
public class RedisCreateReachFirstTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly RedisService sut;

    public RedisCreateReachFirstTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        sut = new RedisService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
            TestServices.NewGate());

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A tenant with one Kubernetes cluster, with or without a stored kubeconfig.</summary>
    private async Task<(Guid TenantId, Guid ClusterId)> SeedAsync(string label, bool withKubeconfig)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = label });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-k8s", ApiServerUrl = $"https://{label}.example",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);

        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }

        return (tenantId, clusterId);
    }

    private async Task<int> RedisRecordsAsync(Guid tenantId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.RedisClusters.CountAsync(c => c.TenantId == tenantId);
    }

    [Fact]
    public async Task A_cluster_with_no_kubeconfig_leaves_nothing_and_the_name_stays_free()
    {
        // Our cluster has no way in yet: the create is refused, and says why.
        (Guid tenantId, Guid clusterId) = await SeedAsync("ours", withKubeconfig: false);

        Func<Task> create = () => sut.CreateClusterAsync(
            tenantId, clusterId, "cache", "caching", 3, "v7.0.15", "1Gi", null, true);

        (await create.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kubeconfig");

        // Nothing was recorded, and no admin password was vaulted for a Redis that does not exist.
        (await RedisRecordsAsync(tenantId)).Should().Be(0);

        await using (ApplicationDbContext read = testDb.CreateContext())
        {
            (await read.VaultSecrets.CountAsync(s => s.RedisClusterId != null)).Should().Be(0);
        }

        k8s.Verify(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Once the kubeconfig is stored, the same name is free to use.
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);

        RedisCluster made = await sut.CreateClusterAsync(
            tenantId, clusterId, "cache", "caching", 3, "v7.0.15", "1Gi", null, true);

        made.Status.Should().Be(RedisClusterStatus.Creating);
        (await RedisRecordsAsync(tenantId)).Should().Be(1);
    }

    [Fact]
    public async Task Another_tenants_cluster_leaves_nothing_on_either_side()
    {
        // The stranger's cluster is reachable — for the stranger. Asked by us, it is not ours.
        (Guid tenantId, _) = await SeedAsync("ours", withKubeconfig: true);
        (Guid strangerId, Guid strangersCluster) = await SeedAsync("theirs", withKubeconfig: true);

        Func<Task> create = () => sut.CreateClusterAsync(
            tenantId, strangersCluster, "cache", "caching", 3, "v7.0.15", "1Gi", null, true);

        await create.Should().ThrowAsync<InvalidOperationException>();

        (await RedisRecordsAsync(tenantId)).Should().Be(0, "no row of ours may point at their cluster");
        (await RedisRecordsAsync(strangerId)).Should().Be(0);

        k8s.Verify(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
