using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The Elasticsearch API's own decisions, on requests that get all the way to the cluster.
///
/// <para><see cref="ElasticsearchApiTests"/> cannot see these: none of its Kubernetes clusters has a
/// kubeconfig, so every request that passes the API's checks ends there with "no way in", and a
/// cluster with no way in has no capacity to measure. Here the cluster has one, and Kubernetes is a
/// mock that reports its nodes, accepts what it is sent, and keeps it to look at.</para>
///
/// <para>The story: a tenant's production cluster runs the ECK operator. An agent creates a search
/// cluster on it, saying as little as it can, and then one the cluster has not the room for.</para>
/// </summary>
public sealed class ElasticsearchThroughTheApiTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();

    /// <summary>Every manifest applied, in order.</summary>
    private readonly List<string> applied = [];

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();

    /// <summary>Two roomy nodes: 8 CPUs and 32Gi between them, nothing running yet.</summary>
    private const string TwoNodes = """
        {"items":[
          {"metadata":{"name":"node-a"},"status":{"allocatable":{"cpu":"4","memory":"16Gi"}}},
          {"metadata":{"name":"node-b"},"status":{"allocatable":{"cpu":"4","memory":"16Gi"}}}
        ]}
        """;

    /// <summary>One small node: 2 CPUs and 4Gi, which the form's defaults do not fit in.</summary>
    private const string OneSmallNode = """
        {"items":[
          {"metadata":{"name":"node-a"},"status":{"allocatable":{"cpu":"2","memory":"4Gi"}}}
        ]}
        """;

    public ElasticsearchThroughTheApiTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        fleet.Setup(f => f.GetClustersAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        fleet.Setup(f => f.GetClusterAsync(tenantId, clusterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntKube.Contracts.Fleet.ClusterSummary(
                clusterId, tenantId, environmentId, "production", "production-k8s", "https://production.example",
                EntKube.Contracts.Fleet.ClusterProvisioningStatus.Registered));

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((manifest, _, _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8s.Setup(x => x.GetJsonAllNamespacesAsync("pods", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""{"items":[]}""");
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A create with nothing but where and what to call it takes the form's defaults: Elasticsearch
    /// 9.5.0 in the search namespace, three masters and two hot nodes, and one Kibana. The answer is
    /// the record, and the manifests say the same.
    /// </summary>
    [Fact]
    public async Task A_create_with_only_a_name_takes_the_forms_defaults()
    {
        await SeedAsync();
        Nodes(TwoNodes);

        ElasticsearchChange<ElasticsearchClusterView> created = await Api().CreateClusterAsync(tenantId, Only("logs"));

        created.Outcome.Should().Be(ElasticsearchOutcome.Done, created.Refusal);
        ElasticsearchClusterView view = created.Value!;
        view.Namespace.Should().Be("search");
        view.Version.Should().Be("9.5.0");
        view.Master.Should().Be(new ElasticsearchTierView(3, "500m", "2Gi", "5Gi"));
        view.Hot.Should().Be(new ElasticsearchTierView(2, "1", "4Gi", "100Gi"));
        view.Warm.Count.Should().Be(0);
        view.Kibana.Should().Be(new ElasticsearchKibanaView(true, 1, "500m", "1Gi"));

        string search = applied.Single(m => m.Contains("kind: Elasticsearch"));
        search.Should().Contain("name: logs").And.Contain("namespace: search").And.Contain("version: 9.5.0")
            .And.Contain("- name: master").And.Contain("- name: hot").And.NotContain("- name: warm");
        applied.Should().ContainSingle(m => m.Contains("kind: Kibana"));
    }

    /// <summary>
    /// A topology the Kubernetes cluster has not the room for is refused as a clash, saying what does
    /// not fit, and nothing is recorded or applied — pods that would stay Pending are not "done".
    /// </summary>
    [Fact]
    public async Task A_cluster_with_too_little_room_is_refused_and_nothing_is_made()
    {
        await SeedAsync();
        Nodes(OneSmallNode);

        ElasticsearchChange<ElasticsearchClusterView> refused = await Api().CreateClusterAsync(tenantId, Only("logs"));

        refused.Outcome.Should().Be(ElasticsearchOutcome.Refused);
        refused.Refusal.Should().Contain("memory").And.Contain("acknowledgeCapacity");
        applied.Should().BeEmpty();
        (await db.ElasticsearchClusters.AnyAsync(c => c.Name == "logs")).Should().BeFalse();
    }

    /// <summary>
    /// The caller may say the cluster is about to grow; then it is created as asked.
    /// </summary>
    [Fact]
    public async Task Acknowledging_the_capacity_creates_it_anyway()
    {
        await SeedAsync();
        Nodes(OneSmallNode);

        ElasticsearchChange<ElasticsearchClusterView> created = await Api().CreateClusterAsync(
            tenantId, Only("logs") with { AcknowledgeCapacity = true });

        created.Outcome.Should().Be(ElasticsearchOutcome.Done, created.Refusal);
        applied.Should().ContainSingle(m => m.Contains("kind: Elasticsearch"));
    }

    // ── Helpers ──

    private NewElasticsearchCluster Only(string name) => new(
        clusterId, name, Namespace: null, Version: null, StorageClass: null, AllowMmap: null, ZoneAware: null,
        Master: null, Hot: null, Warm: null, Cold: null, Ingest: null, Kibana: null, AcknowledgeCapacity: false);

    private void Nodes(string json)
        => k8s.Setup(x => x.GetJsonAllNamespacesAsync("nodes", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(json);

    private ElasticsearchService Elastic() => new(
        testDb.Factory, new ClusterClientFactory(testDb.Factory, k8s.Object), vault,
        new AuditService(testDb.Factory, new DeliveryApi(testDb.Factory)),
        new CatalogApi(testDb.Factory), new DeliveryApi(testDb.Factory),
        TestServices.NewGate(), NullLogger<ElasticsearchService>.Instance);

    private ElasticsearchOperationsApi Api() => new(
        testDb.Factory, Elastic(), new ClusterClientFactory(testDb.Factory, k8s.Object), fleet.Object,
        new CatalogApi(testDb.Factory), new DeliveryApi(testDb.Factory));

    /// <summary>The tenant and its production cluster, with a kubeconfig and the ECK operator.</summary>
    private async Task SeedAsync()
    {
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "production-k8s", ApiServerUrl = "https://production.example",
        });
        await db.SaveChangesAsync();

        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, Name = "eck-operator",
            ReleaseName = "elastic-operator", HelmChartName = "eck-operator",
            ComponentType = "HelmChart", Status = ComponentStatus.Installed, Namespace = "elastic-system",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
