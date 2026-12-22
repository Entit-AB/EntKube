using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's Redis clusters (the OT-Container-Kit Redis Operator) through the API, so an agent can do
/// what an operator does on the Cache tab: create and delete a Redis, bind it to an app's deployment
/// with a key prefix of its own, sync and unbind it, and switch an older Redis to per-app users,
/// without ever being handed a password.
///
/// <para>The story: one tenant runs production on a cluster with the Redis operator, and a lab cluster
/// without it. Production holds three Redis clusters: "cache", born with per-app users, with the app
/// "shop" bound to it under the key prefix "shop-web"; "legacy", a Redis 7 made before per-app users
/// and not yet switched; and "old", a Redis 6 that cannot have them. A second tenant has a cluster, a
/// Redis and a deployment of its own, which every route here must treat as though they do not
/// exist.</para>
///
/// <para>None of the Kubernetes clusters has a kubeconfig. So whatever reaches a live cluster ends with
/// EntKube saying it has no way in. That is how the tests know the request got all the way through
/// the API's own checks and into the service.</para>
///
/// <para>The page's levels: reading is <c>caches:read</c> (Cache: View); binding, unbinding, syncing,
/// a key prefix and the switch to per-app users are <c>caches:write</c> (Edit); creating and deleting a
/// Redis is <c>caches:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class RedisApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid labClusterId = Guid.NewGuid();
    private readonly Guid cacheId = Guid.NewGuid();
    private readonly Guid legacyId = Guid.NewGuid();
    private readonly Guid oldId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid shopDeploymentId = Guid.NewGuid();
    private readonly Guid shopWorkerDeploymentId = Guid.NewGuid();
    private readonly Guid shopBindingId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerRedisId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerDeploymentId = Guid.NewGuid();
    private readonly Guid strangerBindingId = Guid.NewGuid();

    private const string AdminPassword = "admin-password-never-shown";
    private const string AppPassword = "app-password-never-shown";

    public RedisApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private SecretsDbContext SecretsDb() =>
        fixture.Services.GetRequiredService<IDbContextFactory<SecretsDbContext>>().CreateDbContext();

    private string Cache => $"cache-{suffix}";

    private string Legacy => $"legacy-{suffix}";

    private string Old => $"old-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"rdstranger-{suffix}", Slug = $"rdstranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"rdprod-{suffix}" },
            new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"rdlab-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"rdtheirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"rd-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"rd-scust-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Name = $"rd-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = labClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = labId,
                Name = $"rd-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"rd-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"rdshop-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"rdtheirs-{suffix}" });
        db.SaveChanges();

        // Production runs the operator; the lab does not. The stranger's cluster does too.
        db.ClusterComponents.AddRange(
            new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = productionClusterId, Name = "redis-operator",
                ReleaseName = "redis-operator", HelmChartName = "redis-operator", ComponentType = "HelmChart",
                Status = ComponentStatus.Installed, Namespace = "ot-operators",
            },
            new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = strangerClusterId, Name = "redis-operator",
                ReleaseName = "redis-operator", HelmChartName = "redis-operator", ComponentType = "HelmChart",
                Status = ComponentStatus.Installed, Namespace = "ot-operators",
            });
        db.RedisClusters.AddRange(
            new RedisCluster
            {
                Id = cacheId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Cache, Namespace = "caching", ClusterSize = 3, RedisVersion = "v7.0.15", StorageSize = "1Gi",
                StorageClass = "fast", Status = RedisClusterStatus.Running, PerAppUsersSince = DateTime.UtcNow.AddDays(-3),
            },
            new RedisCluster
            {
                Id = legacyId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Legacy, Namespace = "caching", ClusterSize = 3, RedisVersion = "v7.0.15", StorageSize = "1Gi",
                Status = RedisClusterStatus.Running,
            },
            new RedisCluster
            {
                Id = oldId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Old, Namespace = "caching", ClusterSize = 3, RedisVersion = "v6.2.5", StorageSize = "1Gi",
                Status = RedisClusterStatus.Running,
            },
            new RedisCluster
            {
                Id = strangerRedisId, TenantId = strangerTenantId, KubernetesClusterId = strangerClusterId,
                Name = $"theirs-{suffix}", Namespace = "caching", ClusterSize = 3, RedisVersion = "v7.0.15",
                StorageSize = "1Gi", Status = RedisClusterStatus.Running, PerAppUsersSince = DateTime.UtcNow.AddDays(-3),
            });
        db.AppDeployments.AddRange(
            new AppDeployment
            {
                Id = shopDeploymentId, AppId = shopId, Name = $"rdshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = shopWorkerDeploymentId, AppId = shopId, Name = $"rdshop-worker-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shopw-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = strangerDeploymentId, AppId = strangerAppId, Name = $"rdtheirs-web-{suffix}",
                EnvironmentId = strangerEnvironmentId, ClusterId = strangerClusterId,
                Namespace = $"theirs-{suffix}", Type = DeploymentType.Yaml,
            });
        db.SaveChanges();

        db.CacheBindings.AddRange(
            new CacheBinding
            {
                Id = shopBindingId, TenantId = fixture.TokenTenantId, RedisClusterId = cacheId,
                AppDeploymentId = shopDeploymentId, KubernetesSecretName = "shop-redis", KeyPrefix = "shop-web",
                LastSyncedAt = DateTime.UtcNow.AddDays(-1),
            },
            new CacheBinding
            {
                Id = strangerBindingId, TenantId = strangerTenantId, RedisClusterId = strangerRedisId,
                AppDeploymentId = strangerDeploymentId, KubernetesSecretName = "theirs-redis", KeyPrefix = "theirs",
            });
        db.SaveChanges();

        // The admin password and the shop's own password are in the vault, so a route that let
        // either out would be caught.
        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        vault.InitializeVaultAsync(fixture.TokenTenantId).GetAwaiter().GetResult();
        vault.SetRedisClusterSecretAsync(fixture.TokenTenantId, cacheId, "REDIS_PASSWORD", AdminPassword).GetAwaiter().GetResult();
        vault.SetRedisClusterSecretAsync(fixture.TokenTenantId, cacheId, "REDIS_HOST",
            $"{Cache}-leader.caching.svc.cluster.local").GetAwaiter().GetResult();
        vault.SetRedisClusterSecretAsync(fixture.TokenTenantId, cacheId, "REDIS_PORT", "6379").GetAwaiter().GetResult();
        vault.SetRedisClusterSecretAsync(fixture.TokenTenantId, cacheId,
            RedisAcl.PasswordSecretName(shopBindingId), AppPassword).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Guid[] kubernetes = [productionClusterId, labClusterId, strangerClusterId];

        using (SecretsDbContext secrets = SecretsDb())
        {
            using ApplicationDbContext read = Db();
            List<Guid> redis = [.. read.RedisClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)).Select(c => c.Id)];
            List<Guid> ids = [.. secrets.VaultSecrets
                .Where(s => s.RedisClusterId != null && redis.Contains(s.RedisClusterId.Value))
                .Select(s => s.Id)];
            secrets.VaultSecretVersions.RemoveRange(secrets.VaultSecretVersions.Where(v => ids.Contains(v.SecretId)));
            secrets.SaveChanges();
            secrets.VaultSecrets.RemoveRange(secrets.VaultSecrets.Where(s => ids.Contains(s.Id)));
            secrets.SaveChanges();
        }

        using ApplicationDbContext db = Db();
        Guid[] deployments = [shopDeploymentId, shopWorkerDeploymentId, strangerDeploymentId];

        db.CacheBindings.RemoveRange(db.CacheBindings.Where(b => deployments.Contains(b.AppDeploymentId)));
        db.SaveChanges();
        db.RedisClusters.RemoveRange(db.RedisClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)));
        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => kubernetes.Contains(c.ClusterId)));
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => deployments.Contains(d.Id)));
        db.SaveChanges();
        db.Apps.RemoveRange(db.Apps.Where(a => a.Id == shopId || a.Id == strangerAppId));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => kubernetes.Contains(c.Id)));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId));
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == productionId || e.Id == labId || e.Id == strangerEnvironmentId));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private static JsonElement Named(JsonElement array, string name) =>
        array.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    private RedisCluster? Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.RedisClusters.AsNoTracking().SingleOrDefault(c => c.Id == id);
    }

    private CacheBinding? StoredBinding(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.CacheBindings.AsNoTracking().SingleOrDefault(b => b.Id == id);
    }

    private int BindingsOf(Guid deploymentId)
    {
        using ApplicationDbContext db = Db();
        return db.CacheBindings.Count(b => b.AppDeploymentId == deploymentId);
    }

    private int RedisNamed(string name)
    {
        using ApplicationDbContext db = Db();
        return db.RedisClusters.Count(c => c.Name == name);
    }

    private string CreateBody(
        string? name = null, Guid? kubernetesClusterId = null, string ns = "caching", int? clusterSize = null,
        string? redisVersion = null, string? storageSize = null, string? storageClass = null) =>
        JsonSerializer.Serialize(new
        {
            kubernetesClusterId = kubernetesClusterId ?? productionClusterId,
            name = name ?? $"fresh-{suffix}",
            @namespace = ns,
            clusterSize,
            redisVersion,
            storageSize,
            storageClass,
        });

    // ── Reading ──

    /// <summary>
    /// The Redis clusters as EntKube records them: where each runs, its size and version, whether it
    /// gives each app its own user, and how many apps are bound to it. Never its admin password.
    /// </summary>
    [Fact]
    public async Task ListRedisClusters_ShowsTheTenantsClusters_AndNoStrangers_AndNeverAPassword()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/redis-clusters", ApiScopes.CachesRead);
        (HttpStatusCode inLab, JsonElement lab, _) =
            await CallAsync("GET", $"/api/v1/redis-clusters?environmentId={labId}", ApiScopes.CachesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement clusters = body.GetProperty("clusters");
        clusters.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([cacheId, legacyId, oldId])
            .And.NotContain(strangerRedisId);

        JsonElement cache = Named(clusters, Cache);
        cache.GetProperty("kubernetesClusterId").GetGuid().Should().Be(productionClusterId);
        cache.GetProperty("environmentId").GetGuid().Should().Be(productionId);
        cache.GetProperty("clusterSize").GetInt32().Should().Be(3);
        cache.GetProperty("redisVersion").GetString().Should().Be("v7.0.15");
        cache.GetProperty("storageClass").GetString().Should().Be("fast");
        cache.GetProperty("perAppUsers").GetBoolean().Should().BeTrue();
        cache.GetProperty("bindingCount").GetInt32().Should().Be(1);
        cache.GetProperty("status").GetString().Should().Be("Running");
        Named(clusters, Legacy).GetProperty("perAppUsers").GetBoolean().Should().BeFalse();
        raw.Should().NotContain(AdminPassword).And.NotContain(AppPassword);

        inLab.Should().Be(HttpStatusCode.OK);
        lab.GetProperty("clusters").EnumerateArray().Should().BeEmpty("no Redis runs in the lab");
    }

    /// <summary>
    /// One Redis: where applications reach it, which apps are bound and under which user and key
    /// prefix, and its live state. When the cluster cannot be read the stored half still answers,
    /// and says why the live half is missing.
    /// </summary>
    [Fact]
    public async Task GetRedisCluster_ListsItsBindings_AndSaysWhyTheLiveStateIsMissing_AndNeverAPassword()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/redis-clusters/{cacheId}", ApiScopes.CachesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/redis-clusters/{strangerRedisId}", ApiScopes.CachesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("cluster").GetProperty("name").GetString().Should().Be(Cache);
        body.GetProperty("host").GetString().Should().Be($"{Cache}-leader.caching.svc.cluster.local");
        body.GetProperty("port").GetInt32().Should().Be(6379);

        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("deploymentId").GetGuid().Should().Be(shopDeploymentId);
        binding.GetProperty("secretName").GetString().Should().Be("shop-redis");
        binding.GetProperty("keyPrefix").GetString().Should().Be("shop-web");
        binding.GetProperty("username").GetString().Should().Be(RedisAcl.UsernameFor(shopBindingId));

        body.GetProperty("live").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("liveError").GetString().Should().Contain("kubeconfig");
        raw.Should().NotContain(AdminPassword).And.NotContain(AppPassword);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListRedisBindings_ShowsWhatTheDeploymentIsBoundTo_AndNotAStrangersDeployment()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopDeploymentId}/redis-bindings", ApiScopes.CachesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerDeploymentId}/redis-bindings", ApiScopes.CachesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("redisClusterId").GetGuid().Should().Be(cacheId);
        binding.GetProperty("redisClusterName").GetString().Should().Be(Cache);
        binding.GetProperty("secretName").GetString().Should().Be("shop-redis");
        binding.GetProperty("keyPrefix").GetString().Should().Be("shop-web");
        raw.Should().NotContain(AppPassword);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The deployment being the tenant's is not enough: a row that joins it to another tenant's
    /// Redis — however it came to be — names a Redis and a Secret this tenant has no claim to, so
    /// the list leaves it out rather than show it.
    /// </summary>
    [Fact]
    public async Task ListRedisBindings_LeavesOutARowThatJoinsTheDeploymentToAStrangersRedis()
    {
        // Arrange — a stray binding on the shop's worker, pointing at the stranger's Redis.
        Guid strayId = Guid.NewGuid();

        using (ApplicationDbContext db = Db())
        {
            db.CacheBindings.Add(new CacheBinding
            {
                Id = strayId, TenantId = strangerTenantId, RedisClusterId = strangerRedisId,
                AppDeploymentId = shopWorkerDeploymentId, KubernetesSecretName = "stray-redis", KeyPrefix = "stray",
            });
            db.SaveChanges();
        }

        // Act
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopWorkerDeploymentId}/redis-bindings", ApiScopes.CachesRead);

        // Assert — the worker is the tenant's, so it answers; the stray row is not in the answer.
        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("bindings").EnumerateArray().Should().BeEmpty();
        raw.Should().NotContain("stray-redis");
    }

    // ── Creating and deleting a Redis ──

    /// <summary>
    /// What the form would not send, and what would leave the quotes or lines of the manifest it is
    /// written into: the name becomes StatefulSets and Services, the version an image tag, the size
    /// and class a volume's.
    /// </summary>
    [Theory]
    [InlineData("name", "Cache_DB")]
    [InlineData("name", "1cache")]
    [InlineData("name", "a-name-far-too-long-for-the-statefulsets-it-names")]
    [InlineData("namespace", "Ca Ching")]
    [InlineData("clusterSize", "2")]
    [InlineData("clusterSize", "10")]
    [InlineData("redisVersion", "7.0.15")]
    [InlineData("redisVersion", "v5.0.14")]
    [InlineData("redisVersion", "v7.0.15\n    imagePullPolicy: Always")]
    [InlineData("storageSize", "one gigabyte")]
    [InlineData("storageClass", "fast\n  storage: {}")]
    public async Task CreateRedisCluster_RefusesWhatThePageWouldNotOffer(string field, string value)
    {
        string body = field switch
        {
            "name" => CreateBody(name: value),
            "namespace" => CreateBody(ns: value),
            "clusterSize" => CreateBody(clusterSize: int.Parse(value)),
            "redisVersion" => CreateBody(redisVersion: value),
            "storageSize" => CreateBody(storageSize: value),
            _ => CreateBody(storageClass: value),
        };

        (HttpStatusCode status, _, string raw) =
            await CallAsync("POST", "/api/v1/redis-clusters", ApiScopes.CachesManage, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field);
        RedisNamed(value).Should().Be(0);
        RedisNamed($"fresh-{suffix}").Should().Be(0);
    }

    /// <summary>
    /// Where it is to run must be the tenant's, run the operator, and not already hold a Redis of that
    /// name there. A request past all that reaches the service, which says it has no way in, and leaves
    /// nothing behind.
    /// </summary>
    [Fact]
    public async Task CreateRedisCluster_NeedsTheTenantsClusterAndTheOperator_AndAFreeName_ThenReachesTheService()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync("POST", "/api/v1/redis-clusters", ApiScopes.CachesManage,
            CreateBody(kubernetesClusterId: strangerClusterId));
        (HttpStatusCode lab, _, string labRaw) = await CallAsync("POST", "/api/v1/redis-clusters", ApiScopes.CachesManage,
            CreateBody(kubernetesClusterId: labClusterId));
        (HttpStatusCode taken, _, string takenRaw) = await CallAsync("POST", "/api/v1/redis-clusters", ApiScopes.CachesManage,
            CreateBody(name: Cache));
        (HttpStatusCode reached, _, string reachedRaw) = await CallAsync("POST", "/api/v1/redis-clusters", ApiScopes.CachesManage,
            CreateBody());

        theirs.Should().Be(HttpStatusCode.NotFound);
        lab.Should().Be(HttpStatusCode.Conflict, labRaw);
        labRaw.Should().Contain("redis-operator");
        taken.Should().Be(HttpStatusCode.Conflict, takenRaw);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, reachedRaw);
        reachedRaw.Should().Contain("kubeconfig");
        RedisNamed($"fresh-{suffix}").Should().Be(0, "a Redis EntKube could not reach is not recorded");
    }

    /// <summary>
    /// Deleting needs a way into the cluster: without one it is refused before anything changes, and
    /// the Redis is not marked Failed for a delete that never started.
    /// </summary>
    [Fact]
    public async Task DeleteRedisCluster_RefusesWithoutAWayIn_AndChangesNothing_AndNotAStrangers()
    {
        (HttpStatusCode status, _, string raw) =
            await CallAsync("DELETE", $"/api/v1/redis-clusters/{cacheId}", ApiScopes.CachesManage);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("DELETE", $"/api/v1/redis-clusters/{strangerRedisId}", ApiScopes.CachesManage);

        status.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain("kubeconfig");
        Stored(cacheId)!.Status.Should().Be(RedisClusterStatus.Running);
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerRedisId).Should().NotBeNull();
    }

    // ── Per-app users ──

    /// <summary>
    /// A Redis 6 cannot have per-app users. A Redis 7 not yet switched reaches the service, which says
    /// it has no way in, and the switch is not recorded.
    /// </summary>
    [Fact]
    public async Task SwitchRedisToPerAppUsers_NeedsRedis7_ThenReachesTheService_AndNotAStrangers()
    {
        (HttpStatusCode old, _, string oldRaw) =
            await CallAsync("POST", $"/api/v1/redis-clusters/{oldId}/per-app-users", ApiScopes.CachesWrite);
        (HttpStatusCode legacy, _, string legacyRaw) =
            await CallAsync("POST", $"/api/v1/redis-clusters/{legacyId}/per-app-users", ApiScopes.CachesWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/redis-clusters/{strangerRedisId}/per-app-users", ApiScopes.CachesWrite);

        old.Should().Be(HttpStatusCode.Conflict, oldRaw);
        oldRaw.Should().Contain("Redis 7");
        legacy.Should().Be(HttpStatusCode.UnprocessableEntity, legacyRaw);
        legacyRaw.Should().Contain("kubeconfig");
        Stored(legacyId)!.PerAppUsers.Should().BeFalse("the switch is undone when the cluster cannot be reached");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Bindings ──

    private string BindingBody(Guid? redisClusterId = null, string secretName = "worker-redis", string? keyPrefix = null, bool? allKeys = null)
        => JsonSerializer.Serialize(new { redisClusterId = redisClusterId ?? cacheId, secretName, keyPrefix, allKeys });

    /// <summary>
    /// A binding names the tenant's Redis and the tenant's deployment, a Secret name Kubernetes takes,
    /// and either a key prefix Redis can confine a user to or, said outright, all keys.
    /// </summary>
    [Theory]
    [InlineData("secretName", "Worker Redis")]
    [InlineData("keyPrefix", "shop*")]
    [InlineData("keyPrefix", "{shop}")]
    [InlineData("allKeys", "both")]
    public async Task AddRedisBinding_RefusesWhatThePageWouldNotSend(string field, string value)
    {
        string body = field switch
        {
            "secretName" => BindingBody(secretName: value),
            "keyPrefix" => BindingBody(keyPrefix: value),
            _ => BindingBody(keyPrefix: "worker", allKeys: true),
        };

        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/redis-bindings", ApiScopes.CachesWrite, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field == "allKeys" ? "allKeys" : field);
        BindingsOf(shopWorkerDeploymentId).Should().Be(0);
    }

    [Fact]
    public async Task AddRedisBinding_ReachesTheService_AndLeavesNothing_AndNeitherAStrangersRedisNorDeployment()
    {
        (HttpStatusCode theirRedis, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/redis-bindings", ApiScopes.CachesWrite,
            BindingBody(redisClusterId: strangerRedisId));
        (HttpStatusCode theirDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/redis-bindings", ApiScopes.CachesWrite, BindingBody());
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/redis-bindings", ApiScopes.CachesWrite,
            BindingBody(keyPrefix: "worker"));

        theirRedis.Should().Be(HttpStatusCode.NotFound);
        theirDeployment.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        BindingsOf(shopWorkerDeploymentId).Should().Be(0, "a binding whose first sync fails is not kept");
        BindingsOf(strangerDeploymentId).Should().Be(1, "the stranger's own binding is untouched");
    }

    /// <summary>
    /// A binding is reached through its own deployment, and unbinding revokes the app's user first:
    /// without a way into the Redis the binding is kept, so the app is never shown unbound while its
    /// password still works.
    /// </summary>
    [Fact]
    public async Task RemoveRedisBinding_OnlyThroughItsDeployment_AndKeepsItWhenTheUserCannotBeRevoked()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerDeploymentId}/redis-bindings/{shopBindingId}", ApiScopes.CachesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{strangerDeploymentId}/redis-bindings/{strangerBindingId}", ApiScopes.CachesWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopDeploymentId}/redis-bindings/{shopBindingId}", ApiScopes.CachesWrite);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        StoredBinding(shopBindingId).Should().NotBeNull();
        StoredBinding(strangerBindingId).Should().NotBeNull();
    }

    [Fact]
    public async Task SyncRedisBinding_OnlyThroughItsDeployment_ThenReachesTheService()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/redis-bindings/{shopBindingId}/sync", ApiScopes.CachesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/redis-bindings/{strangerBindingId}/sync", ApiScopes.CachesWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopDeploymentId}/redis-bindings/{shopBindingId}/sync", ApiScopes.CachesWrite);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig").And.NotContain(AppPassword).And.NotContain(AdminPassword);
    }

    /// <summary>
    /// A new key prefix is the desired state: it is saved even when the app cannot be synced yet, and
    /// the answer says both, so a caller is not left to guess which half happened.
    /// </summary>
    [Fact]
    public async Task SetRedisKeyPrefix_RefusesABadOne_AndSaysWhenItIsSavedButNotYetSynced()
    {
        (HttpStatusCode bad, _, string badRaw) = await CallAsync(
            "PUT", $"/api/v1/deployments/{shopDeploymentId}/redis-bindings/{shopBindingId}/key-prefix", ApiScopes.CachesWrite,
            JsonSerializer.Serialize(new { keyPrefix = "shop:*" }));
        (HttpStatusCode empty, _, string emptyRaw) = await CallAsync(
            "PUT", $"/api/v1/deployments/{shopDeploymentId}/redis-bindings/{shopBindingId}/key-prefix", ApiScopes.CachesWrite,
            JsonSerializer.Serialize(new { keyPrefix = "" }));
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{strangerDeploymentId}/redis-bindings/{strangerBindingId}/key-prefix", ApiScopes.CachesWrite,
            JsonSerializer.Serialize(new { keyPrefix = "mine" }));

        // An empty prefix is not how every key is asked for: widening an app is said outright.
        empty.Should().Be(HttpStatusCode.BadRequest, emptyRaw);
        emptyRaw.Should().Contain("allKeys");
        StoredBinding(shopBindingId)!.KeyPrefix.Should().Be("shop-web");
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "PUT", $"/api/v1/deployments/{shopDeploymentId}/redis-bindings/{shopBindingId}/key-prefix", ApiScopes.CachesWrite,
            JsonSerializer.Serialize(new { keyPrefix = "shop-v2" }));

        bad.Should().Be(HttpStatusCode.BadRequest, badRaw);
        badRaw.Should().Contain("keyPrefix");
        theirs.Should().Be(HttpStatusCode.NotFound);
        StoredBinding(strangerBindingId)!.KeyPrefix.Should().Be("theirs");

        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("saved");
        CacheBinding shop = StoredBinding(shopBindingId)!;
        shop.KeyPrefix.Should().Be("shop-v2");
        shop.SyncPending.Should().BeTrue("the background reconcile delivers it once the cluster can be reached");
    }
}
