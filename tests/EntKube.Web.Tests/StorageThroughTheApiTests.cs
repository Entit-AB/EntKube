using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The storage API's own decisions, on requests that get all the way to a Kubernetes cluster.
///
/// <para><see cref="StorageApiTests"/> cannot see these: none of its Kubernetes clusters has a
/// kubeconfig and none of its Cleura links has keys in the vault, so every sync that passes the
/// API's checks ends there. Here the cluster has a kubeconfig, the link has keys, and Kubernetes is
/// a mock that keeps every Secret key written, to look at.</para>
///
/// <para>The story: a tenant's shop runs on its production cluster. An agent binds the tenant's
/// media bucket to the shop and syncs it; the bucket's keys must land in the shop's own namespace,
/// in the Secret the binding names, and never in an answer.</para>
/// </summary>
public sealed class StorageThroughTheApiTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();

    /// <summary>Every Secret written key by key: its name, its namespace and the keys.</summary>
    private readonly List<(string Name, string Namespace, IReadOnlyDictionary<string, string?> Keys)> merged = [];

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid deploymentId = Guid.NewGuid();
    private readonly Guid mediaId = Guid.NewGuid();

    private const string MediaAccessKey = "AKMEDIA0123456789";

    private const string MediaSecretKey = "media-secret-0123456789abcdef";

    public StorageThroughTheApiTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        EntKube.Contracts.Fleet.ClusterSummary production = new(
            clusterId, tenantId, environmentId, "production", "production-k8s", "https://production.example",
            EntKube.Contracts.Fleet.ClusterProvisioningStatus.Registered);

        fleet.Setup(f => f.GetClustersAsync(tenantId, It.IsAny<CancellationToken>())).ReturnsAsync([production]);
        fleet.Setup(f => f.GetClusterAsync(tenantId, clusterId, It.IsAny<CancellationToken>())).ReturnsAsync(production);

        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string name, string ns, IReadOnlyDictionary<string, string?> keys,
                       IReadOnlyDictionary<string, string>? _, string _, string? _,
                       CancellationToken _) => merged.Add((name, ns, keys)))
            .ReturnsAsync("patched");

        k8s.Setup(x => x.GetResourceJsonAsync("secret", It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HelmExecutionResult { Success = true, Output = "{\"metadata\":{}}" });

        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Bound with no Secret named, the link goes to the Secret called storage; synced, its keys land
    /// there, in the shop's namespace, and the binding records when. Neither answer carries a key.
    /// </summary>
    [Fact]
    public async Task A_binding_added_and_synced_puts_the_links_keys_in_the_deployments_namespace()
    {
        await SeedAsync();
        StorageOperationsApi api = Api();

        StorageChange<StorageBindingView> added = await api.AddBindingAsync(tenantId, deploymentId, new NewStorageBinding(mediaId, null));

        added.Outcome.Should().Be(StorageOutcome.Done, added.Refusal);
        StorageBindingView binding = added.Value!;
        binding.SecretName.Should().Be("storage");
        binding.Namespace.Should().Be("shop");
        binding.LastSyncedAt.Should().BeNull("nothing has reached the cluster yet");
        merged.Should().BeEmpty();

        StorageChange synced = await api.SyncBindingAsync(tenantId, deploymentId, binding.Id);

        synced.Outcome.Should().Be(StorageOutcome.Done, synced.Refusal);
        (string name, string ns, IReadOnlyDictionary<string, string?> keys) = merged.Should().ContainSingle().Subject;
        name.Should().Be("storage");
        ns.Should().Be("shop");
        keys["STORAGE_ACCESS_KEY"].Should().Be(MediaAccessKey);
        keys["STORAGE_SECRET_KEY"].Should().Be(MediaSecretKey);
        keys["STORAGE_BUCKET"].Should().Be("media");

        StorageBindingView listed = (await api.ListBindingsAsync(tenantId, deploymentId))!.Single();
        listed.LastSyncedAt.Should().NotBeNull();
        listed.ToString().Should().NotContain(MediaAccessKey).And.NotContain(MediaSecretKey);
    }

    /// <summary>
    /// Unbinding removes the binding; deleting the link then takes its keys out of the vault, and the
    /// bucket itself is not asked about.
    /// </summary>
    [Fact]
    public async Task Unbinding_then_deleting_the_link_takes_its_keys_out_of_the_vault()
    {
        await SeedAsync();
        StorageOperationsApi api = Api();
        StorageBindingView binding = (await api.AddBindingAsync(tenantId, deploymentId, new NewStorageBinding(mediaId, "media"))).Value!;

        StorageChange refused = await api.DeleteLinkAsync(tenantId, mediaId);
        // The service's own refusal, answered as a clash, naming the deployment that holds the keys.
        refused.Outcome.Should().Be(StorageOutcome.Refused);
        refused.Refusal.Should().Contain("is still in use").And.Contain("through a storage binding");

        (await api.RemoveBindingAsync(tenantId, deploymentId, binding.Id)).Outcome.Should().Be(StorageOutcome.Done);
        StorageChange deleted = await api.DeleteLinkAsync(tenantId, mediaId);

        deleted.Outcome.Should().Be(StorageOutcome.Done, deleted.Refusal);
        (await vault.GetStorageLinkSecretValueAsync(tenantId, mediaId, "ACCESS_KEY")).Should().BeNull();
        (await db.Set<StorageLink>().AnyAsync(l => l.Id == mediaId)).Should().BeFalse();
    }

    // ── Helpers ──

    private StorageOperationsApi Api()
    {
        Mock<IHttpClientFactory> http = new();
        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(http.Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        OpenStackS3Service s3 = new(vault, httpFactory, keystone);
        StorageLinkClientFactory clients = new(vault, testDb.Factory, httpFactory, keystone);
        ClusterClientFactory clusters = new(testDb.Factory, k8s.Object);

        StorageService storage = new(
            testDb.Factory, vault, s3, keystone, relay, tunnel, agents, k8s.Object,
            clusters, new CatalogApi(testDb.Factory), clients, configuration: null, gate: TestServices.NewGate());

        return new StorageOperationsApi(testDb.Factory, storage, clusters, fleet.Object, new DeliveryApi(testDb.Factory));
    }

    /// <summary>The tenant, its production cluster with a kubeconfig, the shop deployed on it, and a Cleura bucket with keys.</summary>
    private async Task SeedAsync()
    {
        Guid customerId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "production-k8s", ApiServerUrl = "https://production.example",
        });
        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Shop customer" });
        await db.SaveChangesAsync();

        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "shop" });
        await db.SaveChangesAsync();

        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "shop-web", Type = DeploymentType.Manual,
            ClusterId = clusterId, EnvironmentId = environmentId, Namespace = "shop",
        });
        db.Set<StorageLink>().Add(new StorageLink
        {
            Id = mediaId, TenantId = tenantId, EnvironmentId = environmentId, Name = "media",
            Provider = StorageProvider.CleuraS3, Endpoint = "https://s3-kna1.example.invalid:8080",
            BucketName = "media", Region = "Kna1",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await vault.SetStorageLinkSecretAsync(tenantId, mediaId, "ACCESS_KEY", MediaAccessKey, default);
        await vault.SetStorageLinkSecretAsync(tenantId, mediaId, "SECRET_KEY", MediaSecretKey, default);
    }
}
