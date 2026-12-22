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
/// The Redis API's own decisions, on requests that get all the way to the cluster.
///
/// <para><see cref="RedisApiTests"/> cannot see these: none of its Kubernetes clusters has a
/// kubeconfig, so every request that passes the API's checks ends there with "no way in". Here the
/// cluster has one, and Kubernetes is a mock that accepts what it is sent and keeps it to look at.</para>
///
/// <para>The story: the app "shop" has a deployment "web" on a cluster that runs the Redis operator,
/// next to "sessions", a Redis 6 — old enough that every app bound to it gets the admin password, so
/// a binding never needs to reach a Redis pod and the test can watch the app's Secret alone.</para>
/// </summary>
public sealed class RedisThroughTheApiTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();

    /// <summary>Every manifest applied, in order.</summary>
    private readonly List<string> applied = [];

    /// <summary>The keys written into the app's Secret by the last sync.</summary>
    private IReadOnlyDictionary<string, string?>? secretKeys;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid sessionsId = Guid.NewGuid();
    private readonly Guid deploymentId = Guid.NewGuid();

    public RedisThroughTheApiTests()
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
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyDictionary<string, string?>, IReadOnlyDictionary<string, string>?, string, string?, CancellationToken>(
                (_, _, keys, _, _, _, _) => secretKeys = keys)
            .ReturnsAsync(string.Empty);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A binding sent without a key prefix is confined to one made from the app's and deployment's
    /// names, as the page suggests it — not given every key because nothing was said.
    /// </summary>
    [Fact]
    public async Task A_binding_without_a_prefix_is_confined_to_one_made_from_the_apps_names()
    {
        await SeedAsync();

        RedisChange<RedisBindingView> added = await Api().AddBindingAsync(
            tenantId, deploymentId, new NewRedisBinding(sessionsId, "shop-redis", KeyPrefix: null, AllKeys: false));

        added.Outcome.Should().Be(RedisOutcome.Done, added.Refusal);
        added.Value!.KeyPrefix.Should().Be("shop-web");
        added.Value.SecretName.Should().Be("shop-redis");
        added.Value.Username.Should().Be("default", "a Redis 6 hands every app the admin user");

        CacheBinding stored = await db.CacheBindings.AsNoTracking().SingleAsync(b => b.Id == added.Value.Id);
        stored.KeyPrefix.Should().Be("shop-web");
        secretKeys!["REDIS_KEY_PREFIX"].Should().Be("shop-web:", "the app is told the prefix it is held to");
    }

    /// <summary>Every key, only when that is said outright.</summary>
    [Fact]
    public async Task A_binding_given_every_key_has_no_prefix()
    {
        await SeedAsync();

        RedisChange<RedisBindingView> added = await Api().AddBindingAsync(
            tenantId, deploymentId, new NewRedisBinding(sessionsId, "shop-redis", KeyPrefix: null, AllKeys: true));

        added.Outcome.Should().Be(RedisOutcome.Done, added.Refusal);
        added.Value!.KeyPrefix.Should().BeNull();
        secretKeys!["REDIS_KEY_PREFIX"].Should().Be("");
    }

    /// <summary>
    /// A prefix changed through the API reaches the record and the app's Secret together, and
    /// widening to every key is a prefix of none.
    /// </summary>
    [Fact]
    public async Task A_new_prefix_reaches_the_record_and_the_apps_secret_and_every_key_clears_it()
    {
        await SeedAsync();
        RedisBindingView bound = (await Api().AddBindingAsync(
            tenantId, deploymentId, new NewRedisBinding(sessionsId, "shop-redis", "shop", AllKeys: false))).Value!;

        RedisChange<RedisBindingView> narrowed = await Api().SetKeyPrefixAsync(
            tenantId, deploymentId, bound.Id, "shop-v2", allKeys: false);

        narrowed.Outcome.Should().Be(RedisOutcome.Done, narrowed.Refusal);
        narrowed.Value!.KeyPrefix.Should().Be("shop-v2");
        narrowed.Value.SyncPending.Should().BeFalse("the sync went through");
        secretKeys!["REDIS_KEY_PREFIX"].Should().Be("shop-v2:");

        RedisChange<RedisBindingView> widened = await Api().SetKeyPrefixAsync(
            tenantId, deploymentId, bound.Id, keyPrefix: null, allKeys: true);

        widened.Outcome.Should().Be(RedisOutcome.Done, widened.Refusal);
        widened.Value!.KeyPrefix.Should().BeNull();
        secretKeys!["REDIS_KEY_PREFIX"].Should().Be("");
    }

    /// <summary>
    /// A create with nothing but where and what to call it takes the form's defaults: three shards of
    /// Redis v7.0.15, one gigabyte each, born with per-app users. The answer is the record.
    /// </summary>
    [Fact]
    public async Task A_create_with_only_a_name_takes_the_forms_defaults()
    {
        await SeedAsync();

        RedisChange<RedisClusterView> created = await Api().CreateClusterAsync(tenantId,
            new NewRedisCluster(clusterId, "cache", "caching", null, null, null, null, null));

        created.Outcome.Should().Be(RedisOutcome.Done, created.Refusal);
        created.Value!.Status.Should().Be("Creating");
        created.Value.ClusterSize.Should().Be(3);
        created.Value.RedisVersion.Should().Be("v7.0.15");
        created.Value.StorageSize.Should().Be("1Gi");
        created.Value.PersistenceEnabled.Should().BeTrue();
        created.Value.PerAppUsers.Should().BeTrue();

        string redisCluster = applied.Single(m => m.Contains("kind: RedisCluster"));
        redisCluster.Should().Contain("name: cache").And.Contain("clusterSize: 3")
            .And.Contain("image: quay.io/opstree/redis:v7.0.15").And.Contain("storage: 1Gi");
    }

    // ── Helpers ──

    private RedisService Redis() => new(
        testDb.Factory, new ClusterClientFactory(testDb.Factory, k8s.Object), vault,
        new CatalogApi(testDb.Factory), new DeliveryApi(testDb.Factory));

    private RedisOperationsApi Api() => new(
        testDb.Factory, Redis(), new ClusterClientFactory(testDb.Factory, k8s.Object), fleet.Object,
        new CatalogApi(testDb.Factory), new DeliveryApi(testDb.Factory));

    /// <summary>
    /// The tenant, its production cluster with a kubeconfig and the Redis operator, the Redis 6
    /// "sessions" with its address and admin password in the vault, and shop's "web" deployment.
    /// </summary>
    private async Task SeedAsync()
    {
        Guid customerId = Guid.NewGuid(), appId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "production-k8s", ApiServerUrl = "https://production.example",
        });
        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Shop Ltd" });
        await db.SaveChangesAsync();

        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "shop" });
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, Name = "redis-operator", ReleaseName = "redis-operator",
            HelmChartName = "redis-operator", ComponentType = "HelmChart",
            Status = ComponentStatus.Installed, Namespace = "ot-operators",
        });
        db.RedisClusters.Add(new RedisCluster
        {
            Id = sessionsId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "sessions",
            Namespace = "caching", ClusterSize = 3, RedisVersion = "v6.2.5", StorageSize = "1Gi",
            Status = RedisClusterStatus.Running,
        });
        await db.SaveChangesAsync();

        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "web", EnvironmentId = environmentId,
            ClusterId = clusterId, Namespace = "shop", Type = DeploymentType.Yaml,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await vault.SetRedisClusterSecretAsync(tenantId, sessionsId, "REDIS_PASSWORD", "sessions-admin");
        await vault.SetRedisClusterSecretAsync(tenantId, sessionsId, "REDIS_HOST", "sessions-leader.caching.svc.cluster.local");
        await vault.SetRedisClusterSecretAsync(tenantId, sessionsId, "REDIS_PORT", "6379");
    }
}
