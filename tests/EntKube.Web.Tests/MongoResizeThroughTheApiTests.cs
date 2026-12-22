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
/// Resizing a MongoDB cluster through the API, all the way to the cluster.
///
/// <para>The service sets each CPU and memory value to exactly what it is given, and an empty
/// value removes it, because the page always sends all four. An agent sends only what it wants
/// to change. So the API fills in what was not sent from what is stored. Otherwise a resize
/// that named only the memory limit would quietly remove the CPU request, the CPU limit and the
/// memory request, and roll every member to run without them.</para>
///
/// <para><see cref="MongoApiTests"/> cannot see this: none of its Kubernetes clusters has a
/// kubeconfig, so every resize there stops before anything is written. Here the cluster has
/// one, and Kubernetes is a mock that accepts what it is sent.</para>
/// </summary>
public sealed class MongoResizeThroughTheApiTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid mongoClusterId = Guid.NewGuid();

    public MongoResizeThroughTheApiTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        fleet.Setup(f => f.GetClustersAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// An agent raises the memory limit and says nothing else. The memory limit changes; the CPU
    /// request and limit and the memory request the cluster already had stay as they were, in
    /// EntKube's record and in the manifest applied to the cluster.
    /// </summary>
    [Fact]
    public async Task A_resize_that_names_only_the_memory_limit_keeps_the_other_resources()
    {
        await SeedAsync();

        MongoChange<MongoClusterView> resized = await Api().ResizeClusterAsync(
            tenantId, mongoClusterId, new MongoResize(null, null, null, null, "4Gi"));

        resized.Outcome.Should().Be(MongoOutcome.Done, resized.Refusal);

        MongoCluster stored = await db.MongoClusters.AsNoTracking().SingleAsync(c => c.Id == mongoClusterId);
        stored.MemoryLimit.Should().Be("4Gi");
        stored.CpuRequest.Should().Be("500m", "a resize that does not name the CPU request leaves it");
        stored.CpuLimit.Should().Be("1");
        stored.MemoryRequest.Should().Be("1Gi");

        k8s.Verify(x => x.ApplyManifestAsync(
            It.Is<string>(m => m.Contains("kind: MongoDBCommunity") && m.Contains("500m") && m.Contains("4Gi")),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An empty value is how a caller removes one request or limit, and only that one.</summary>
    [Fact]
    public async Task An_empty_value_removes_that_resource_only()
    {
        await SeedAsync();

        MongoChange<MongoClusterView> resized = await Api().ResizeClusterAsync(
            tenantId, mongoClusterId, new MongoResize(null, "", null, null, null));

        resized.Outcome.Should().Be(MongoOutcome.Done, resized.Refusal);

        MongoCluster stored = await db.MongoClusters.AsNoTracking().SingleAsync(c => c.Id == mongoClusterId);
        stored.CpuRequest.Should().BeNull();
        stored.CpuLimit.Should().Be("1");
        stored.MemoryRequest.Should().Be("1Gi");
        stored.MemoryLimit.Should().Be("2Gi");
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

    /// <summary>A running three-member cluster with all four resources set, on a Kubernetes cluster EntKube can reach.</summary>
    private async Task SeedAsync()
    {
        Guid environmentId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        await db.SaveChangesAsync();

        db.MongoClusters.Add(new MongoCluster
        {
            Id = mongoClusterId, TenantId = tenantId, KubernetesClusterId = clusterId,
            Name = "orders", Namespace = "databases", MongoVersion = "8.0.12", Members = 3, StorageSize = "10Gi",
            CpuRequest = "500m", CpuLimit = "1", MemoryRequest = "1Gi", MemoryLimit = "2Gi",
            Status = MongoClusterStatus.Running,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
