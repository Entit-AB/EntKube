using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Creating a MongoDB cluster on a Kubernetes cluster EntKube cannot reach.
///
/// <para>The service saved the new cluster's record ("Creating") and generated its admin password
/// into the vault before it asked for a way into the Kubernetes cluster. Without one it stopped
/// there and left both behind. The record was listed as a cluster that was being made and never
/// would be, and its name was taken for the retry. A Postgres cluster asks first, so it leaves
/// nothing behind.</para>
///
/// <para>Now EntKube makes sure it can reach the Kubernetes cluster before it writes anything, so
/// a cluster it cannot reach leaves no record and no password.</para>
/// </summary>
public class MongoCreateClusterTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId;

    public MongoCreateClusterTests()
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

    [Fact]
    public async Task A_cluster_on_a_kubernetes_cluster_entkube_cannot_reach_leaves_no_record_and_no_password()
    {
        await SeedAsync(withKubeconfig: false);

        Func<Task> create = () => Mongo().CreateClusterAsync(
            tenantId, clusterId, "orders", "databases", members: 3, storageSize: "10Gi",
            storageLinkId: null, backupSchedule: null);

        await create.Should().ThrowAsync<InvalidOperationException>();
        (await db.MongoClusters.AnyAsync()).Should().BeFalse("a cluster that was never made must not be listed");
        (await db.VaultSecrets.AnyAsync(s => s.MongoClusterId != null)).Should().BeFalse("nor its admin password kept");
    }

    [Fact]
    public async Task A_cluster_on_a_kubernetes_cluster_entkube_can_reach_is_recorded_and_applied()
    {
        await SeedAsync(withKubeconfig: true);

        MongoCluster created = await Mongo().CreateClusterAsync(
            tenantId, clusterId, "orders", "databases", members: 3, storageSize: "10Gi",
            storageLinkId: null, backupSchedule: null);

        (await db.MongoClusters.SingleAsync()).Id.Should().Be(created.Id);
        (await vault.GetMongoClusterSecretValueAsync(tenantId, created.Id, "ADMIN_PASSWORD")).Should().NotBeNullOrEmpty();
        k8s.Verify(x => x.ApplyManifestAsync(It.Is<string>(m => m.Contains("kind: MongoDBCommunity")),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Helpers ──

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>A tenant with a Kubernetes cluster running the MongoDB Community Operator, its kubeconfig in the vault unless told not to.</summary>
    private async Task SeedAsync(bool withKubeconfig)
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, Name = "mongodb-community-operator",
            HelmChartName = "community-operator", ComponentType = "HelmChart",
            Namespace = "mongodb-system", Status = Data.ComponentStatus.Installed,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);

        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }
    }
}
