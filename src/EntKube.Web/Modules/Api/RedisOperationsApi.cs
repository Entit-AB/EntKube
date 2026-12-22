using System.Text.RegularExpressions;
using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Data services' implementation of <see cref="IRedisOperations"/>: the Cache tab's Redis clusters,
/// for a caller that has no page.
///
/// <para>The story: an agent asks for something done to a Redis. First we make sure everything it
/// names belongs to the tenant: the Redis, the Kubernetes cluster under it, the deployment. A binding
/// named through a deployment must really be that deployment's. Anything else is "not found", exactly
/// as another tenant's would be.</para>
///
/// <para>Then we check the request the way the tab's form does, because <see cref="RedisService"/>
/// trusts its form, and more strictly where the form's value is written into a manifest: a name, a
/// version, a size or a storage class that could leave its line would rewrite the RedisCluster. Then
/// what would clash: a name taken, no operator to run it, a Redis too old for per-app users, no way
/// into the cluster. Only then does the service act, and if it refuses, the refusal comes back with
/// its reason.</para>
///
/// <para>Nothing here hands out a password. The admin password, and each app's own, go from the vault
/// into Secrets; the answer names the Secrets and the user an app connects as.</para>
/// </summary>
public sealed partial class RedisOperationsApi(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    RedisService redis,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.Delivery.IDeliveryApi delivery) : IRedisOperations
{
    /// <summary>The port every Redis EntKube makes answers on.</summary>
    private const int RedisPort = 6379;

    /// <summary>
    /// The longest name a new Redis may have. The operator names its StatefulSets <c>{name}-leader</c>
    /// and <c>{name}-follower</c>, and Kubernetes labels each pod with its StatefulSet's name and an
    /// eleven-character revision suffix, which must fit in 63. So <c>{name}-follower</c> is at most 52.
    /// </summary>
    private const int MaxNewClusterNameLength = 43;

    // ── Reading ──

    public async Task<IReadOnlyList<RedisClusterView>> ListClustersAsync(
        Guid tenantId, Guid? environmentId, CancellationToken ct = default)
    {
        // The Kubernetes clusters belong to Fleet. We ask Fleet once, for the tenant, for their names
        // and environments, and filter by environment using Fleet's answer.
        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);
        Dictionary<Guid, int> bindingCounts = await BindingCountsAsync(tenantId, ct);

        List<RedisCluster> stored = await redis.GetClustersAsync(tenantId, ct);

        return [.. stored
            .Where(c => environmentId is null
                || (kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k) && k.EnvironmentId == environmentId))
            .Select(c => View(c, kubernetes, bindingCounts))];
    }

    public async Task<RedisClusterDetailView?> GetClusterAsync(Guid tenantId, Guid redisClusterId, CancellationToken ct = default)
    {
        RedisCluster? stored = await FindClusterAsync(tenantId, redisClusterId, ct);

        if (stored is null)
        {
            return null;
        }

        // The apps bound to it, as the tab lists them under the cluster.
        List<CacheBinding> bindings = await redis.GetCacheBindingsAsync(tenantId, redisClusterId, ct);
        IReadOnlyList<RedisBindingView> bindingViews = [.. bindings.Select(b => View(b, stored))];
        string host = $"{stored.Name}-leader.{stored.Namespace}.svc.cluster.local";

        // The live half needs a way into the cluster. Without one we say so, rather than let the
        // service's "unable to reach" stand for every reason there is.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new RedisClusterDetailView(await ViewOfAsync(tenantId, stored, ct), host, RedisPort, bindingViews, null,
                "EntKube has no stored kubeconfig for the Kubernetes cluster this runs on, so its live state cannot be read.");
        }

        // The page's detail: the operator's count of ready leaders and followers, and the pods. It
        // also moves the recorded status to Running once every node is ready, so the record is read
        // back after it.
        RedisClusterDetail? live = await redis.GetClusterDetailAsync(tenantId, redisClusterId, ct);
        RedisCluster current = await FindClusterAsync(tenantId, redisClusterId, ct) ?? stored;

        if (live is null || live.Phase == "Unable to reach cluster")
        {
            return new RedisClusterDetailView(await ViewOfAsync(tenantId, current, ct), host, RedisPort, bindingViews, null,
                "The Kubernetes cluster did not answer, so the live state could not be read.");
        }

        return new RedisClusterDetailView(await ViewOfAsync(tenantId, current, ct), host, RedisPort, bindingViews, Live(live), null);
    }

    public async Task<IReadOnlyList<RedisBindingView>?> ListBindingsAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<CacheBinding> bindings = await db.CacheBindings.AsNoTracking()
            .Include(b => b.RedisCluster)
            .Include(b => b.AppDeployment)
            .Where(b => b.AppDeploymentId == deploymentId && b.TenantId == tenantId && b.RedisCluster.TenantId == tenantId)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);

        return [.. bindings.Select(b => View(b, b.RedisCluster))];
    }

    // ── Creating and deleting a Redis ──

    public async Task<RedisChange<RedisClusterView>> CreateClusterAsync(
        Guid tenantId, NewRedisCluster request, CancellationToken ct = default)
    {
        // Where it is to run must belong to the tenant.
        if (await fleet.GetClusterAsync(tenantId, request.KubernetesClusterId, ct) is null)
        {
            return RedisChange<RedisClusterView>.NotFound;
        }

        // What the form would have offered, with the form's defaults where nothing was said.
        string name = (request.Name ?? "").Trim();
        string ns = (request.Namespace ?? "").Trim();
        int size = request.ClusterSize ?? 3;
        string version = request.RedisVersion?.Trim() ?? "v7.0.15";
        string storage = request.StorageSize?.Trim() ?? "1Gi";
        string? storageClass = string.IsNullOrWhiteSpace(request.StorageClass) ? null : request.StorageClass.Trim();
        bool persistence = request.PersistenceEnabled ?? true;

        // Each of these is written into the RedisCluster manifest line by line, so a value that is
        // not exactly what it claims to be could add lines of its own.
        string? wrong =
            WhyNotANewClusterName(name)
            ?? WhyNotANamespace(ns)
            ?? (size is < 3 or > 9 ? "clusterSize is 3 to 9 shards." : null)
            ?? WhyNotAVersion(version)
            ?? (!CnpgStorage.IsValidSize(storage) ? $"storageSize '{storage}' is not a storage size. Use a Kubernetes quantity such as 1Gi." : null)
            ?? (storageClass is not null && !(storageClass.Length <= 253 && DnsSubdomain().IsMatch(storageClass))
                ? "storageClass is a StorageClass name: lower-case letters, digits, '-' and '.'." : null);

        if (wrong is not null)
        {
            return new RedisChange<RedisClusterView>(RedisOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(request.KubernetesClusterId, ns, name, ct) is { } taken)
        {
            return new RedisChange<RedisClusterView>(RedisOutcome.Refused, taken, null);
        }

        // The operator runs the Redis; without it the manifest would not even be accepted. Asked of
        // this Kubernetes cluster, under the names the tab accepts it by.
        bool operatorInstalled = (await catalog.GetComponentsForClusterAsync(tenantId, request.KubernetesClusterId, ct))
            .Any(c => (c.Name == "redis-operator" || c.ReleaseName == "redis-operator")
                && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);

        if (!operatorInstalled)
        {
            return new RedisChange<RedisClusterView>(RedisOutcome.Refused,
                "The Redis operator is not installed on this Kubernetes cluster. Install the 'redis-operator' component first.",
                null);
        }

        return await AttemptAsync(async () =>
        {
            RedisCluster created = await redis.CreateClusterAsync(
                tenantId, request.KubernetesClusterId, name, ns, size, version, storage, storageClass, persistence, ct);

            return await ViewOfAsync(tenantId, created, ct);
        });
    }

    public async Task<RedisChange> DeleteClusterAsync(Guid tenantId, Guid redisClusterId, CancellationToken ct = default)
    {
        RedisCluster? stored = await FindClusterAsync(tenantId, redisClusterId, ct);

        if (stored is null)
        {
            return RedisChange.NotFound;
        }

        // The service marks the Redis "Deleting" and then "Failed" when it cannot reach the cluster.
        // Asked here first, a delete that could never start changes nothing at all.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new RedisChange(RedisOutcome.Refused,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so it cannot delete it there. Nothing was changed.");
        }

        return await AttemptAsync(() => redis.DeleteClusterAsync(tenantId, redisClusterId, ct));
    }

    public async Task<RedisChange<RedisPerAppUsersSwitch>> SwitchToPerAppUsersAsync(
        Guid tenantId, Guid redisClusterId, CancellationToken ct = default)
    {
        RedisCluster? stored = await FindClusterAsync(tenantId, redisClusterId, ct);

        if (stored is null)
        {
            return RedisChange<RedisPerAppUsersSwitch>.NotFound;
        }

        // Users of their own came with Redis 7. An older Redis keeps handing every app its admin
        // password, and the way out is a new Redis, not a switch.
        if (!RedisAcl.SupportsPerAppUsers(stored.RedisVersion))
        {
            return new RedisChange<RedisPerAppUsersSwitch>(RedisOutcome.Refused,
                $"Per-app users need Redis 7 or later, and {stored.Name} runs {stored.RedisVersion}.", null);
        }

        return await AttemptAsync(async () =>
        {
            (int moved, IReadOnlyList<string> failures) = await redis.EnablePerAppUsersAsync(tenantId, redisClusterId, ct);

            return new RedisPerAppUsersSwitch(moved, failures);
        });
    }

    // ── Bindings ──

    public async Task<RedisChange<RedisBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewRedisBinding request, CancellationToken ct = default)
    {
        // Both ends must be the tenant's: the deployment the credentials go to, and the Redis.
        EntKube.Contracts.Delivery.DeploymentSummary? deployment = await delivery.GetDeploymentAsync(tenantId, deploymentId, ct);
        RedisCluster? cluster = await FindClusterAsync(tenantId, request.RedisClusterId, ct);

        if (deployment is null || cluster is null)
        {
            return RedisChange<RedisBindingView>.NotFound;
        }

        // The Secret the credentials go into must be one Kubernetes takes.
        string secret = (request.SecretName ?? "").Trim();

        if (!(secret.Length is > 0 and <= 253 && DnsSubdomain().IsMatch(secret)))
        {
            return new RedisChange<RedisBindingView>(RedisOutcome.Invalid,
                "secretName is a Kubernetes Secret name: lower-case letters, digits, '-' and '.', "
                + "starting and ending with a letter or digit.", null);
        }

        // The keys the app may touch. All of them only when that is said outright; otherwise the
        // prefix sent, or, as on the page, one made from the app's and deployment's names.
        string? sentPrefix = RedisAcl.NormalizePrefix(request.KeyPrefix);

        if (request.AllKeys && sentPrefix is not null)
        {
            return new RedisChange<RedisBindingView>(RedisOutcome.Invalid,
                "allKeys gives the app every key on the Redis, and keyPrefix confines it to some: send one or the other.", null);
        }

        string? prefix = request.AllKeys
            ? null
            : sentPrefix ?? RedisAcl.SuggestPrefix($"{deployment.AppName}-{deployment.Name}");

        if (RedisAcl.DescribeInvalidPrefix(prefix) is { } badPrefix)
        {
            return new RedisChange<RedisBindingView>(RedisOutcome.Invalid, $"keyPrefix: {badPrefix}", null);
        }

        return await AttemptAsync(async () =>
        {
            CacheBinding made = await redis.CreateCacheBindingAsync(tenantId, cluster.Id, deploymentId, secret, prefix, ct);

            return await BindingViewOfAsync(tenantId, deploymentId, made.Id, ct);
        });
    }

    public async Task<RedisChange<RedisBindingRemoved>> RemoveBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return RedisChange<RedisBindingRemoved>.NotFound;
        }

        // The service revokes the app's user first and keeps the binding when it cannot; what it
        // could not take back comes back as a warning.
        return await AttemptAsync(async () =>
            new RedisBindingRemoved(await redis.DeleteCacheBindingAsync(tenantId, bindingId, ct)));
    }

    public async Task<RedisChange> SyncBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return RedisChange.NotFound;
        }

        return await AttemptAsync(() => redis.SyncCacheBindingAsync(tenantId, bindingId, ct));
    }

    public async Task<RedisChange<RedisBindingView>> SetKeyPrefixAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, string? keyPrefix, bool allKeys, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return RedisChange<RedisBindingView>.NotFound;
        }

        // Widening an app to every key is said outright, never read into an empty prefix.
        string? prefix = RedisAcl.NormalizePrefix(keyPrefix);

        string? wrong = (allKeys, prefix) switch
        {
            (true, not null) => "allKeys gives the app every key on the Redis, and keyPrefix confines it to some: send one or the other.",
            (false, null) => "keyPrefix is the prefix to confine the app to; to give it every key, send allKeys: true instead.",
            _ => RedisAcl.DescribeInvalidPrefix(prefix) is { } bad ? $"keyPrefix: {bad}" : null,
        };

        if (wrong is not null)
        {
            return new RedisChange<RedisBindingView>(RedisOutcome.Invalid, wrong, null);
        }

        // The service saves the prefix first and then syncs. When the sync fails, its refusal says
        // the prefix is saved and when EntKube tries again.
        return await AttemptAsync(async () =>
        {
            await redis.SetCacheBindingKeyPrefixAsync(tenantId, bindingId, prefix, ct);

            return await BindingViewOfAsync(tenantId, deploymentId, bindingId, ct);
        });
    }

    // ── What every request asks first ──

    private async Task<RedisCluster?> FindClusterAsync(Guid tenantId, Guid redisClusterId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.RedisClusters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == redisClusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>
    /// A binding of this tenant's, reached through the deployment it belongs to; null for any other,
    /// so a binding cannot be reached through a deployment it is not on.
    /// </summary>
    private async Task<CacheBinding?> FindBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.CacheBindings.AsNoTracking()
            .Include(b => b.RedisCluster)
            .Include(b => b.AppDeployment)
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.AppDeploymentId == deploymentId
                && b.TenantId == tenantId && b.RedisCluster.TenantId == tenantId, ct);
    }

    private async Task<RedisBindingView> BindingViewOfAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct)
    {
        CacheBinding binding = await FindBindingAsync(tenantId, deploymentId, bindingId, ct)
            ?? throw new InvalidOperationException("The binding was saved and then could not be read back.");

        return View(binding, binding.RedisCluster);
    }

    /// <summary>A Redis already of that name in that namespace, said as a refusal; null when free.</summary>
    private async Task<string?> NameTakenAsync(Guid kubernetesClusterId, string ns, string name, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        bool taken = await db.RedisClusters.AnyAsync(
            c => c.KubernetesClusterId == kubernetesClusterId && c.Namespace == ns && c.Name == name, ct);

        return taken ? $"There is already a Redis cluster named '{name}' in namespace '{ns}' on that Kubernetes cluster." : null;
    }

    private async Task<Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary>> KubernetesClustersAsync(Guid tenantId, CancellationToken ct)
        => (await fleet.GetClustersAsync(tenantId, ct)).ToDictionary(c => c.Id);

    private async Task<Dictionary<Guid, int>> BindingCountsAsync(Guid tenantId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.CacheBindings.AsNoTracking()
            .Where(b => b.TenantId == tenantId)
            .GroupBy(b => b.RedisClusterId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
    }

    private async Task<RedisClusterView> ViewOfAsync(Guid tenantId, RedisCluster cluster, CancellationToken ct)
        => View(cluster, await KubernetesClustersAsync(tenantId, ct), await BindingCountsAsync(tenantId, ct));

    /// <summary>
    /// The service's answer, or its refusal. It says no by throwing <see cref="InvalidOperationException"/>
    /// with the reason (no kubeconfig, a cluster that will not answer, a Secret or key prefix another
    /// binding has, an app's user that could not be revoked), and by then every check of ours has
    /// passed, so the reason is the caller's to read.
    /// </summary>
    private static async Task<RedisChange<T>> AttemptAsync<T>(Func<Task<T>> act) where T : class
    {
        try
        {
            return new RedisChange<T>(RedisOutcome.Done, null, await act());
        }
        catch (InvalidOperationException refused)
        {
            return new RedisChange<T>(RedisOutcome.Failed, refused.Message, null);
        }
    }

    private static async Task<RedisChange> AttemptAsync(Func<Task> act)
    {
        try
        {
            await act();
            return RedisChange.Done;
        }
        catch (InvalidOperationException refused)
        {
            return new RedisChange(RedisOutcome.Failed, refused.Message);
        }
    }

    // ── Names, versions and sizes ──

    /// <summary>
    /// The name becomes the operator's StatefulSets and Services, which Kubernetes holds to a DNS
    /// label that starts with a letter, short enough for its pods' labels.
    /// </summary>
    private static string? WhyNotANewClusterName(string name)
        => name.Length is > 0 and <= MaxNewClusterNameLength && ServiceLabel().IsMatch(name)
            ? null
            : $"name is lower-case letters, digits and '-', starting with a letter and ending with a letter or digit, "
              + $"at most {MaxNewClusterNameLength} characters, so the StatefulSets the operator names after it fit.";

    private static string? WhyNotANamespace(string ns)
        => ns.Length is > 0 and <= 63 && NamespaceLabel().IsMatch(ns)
            ? null
            : "namespace is lower-case letters, digits and '-', starting and ending with a letter or digit, at most 63 characters.";

    /// <summary>
    /// The version is the image's tag, written into the manifest as it is, and its major is the
    /// operator's cluster version. The operator builds clusters from Redis 6 on.
    /// </summary>
    private static string? WhyNotAVersion(string version)
    {
        Match m = RedisVersion().Match(version);

        return m.Success && int.Parse(m.Groups[1].Value) >= 6
            ? null
            : "redisVersion is an image tag of Redis 6 or later, such as v7.0.15.";
    }

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex ServiceLabel();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NamespaceLabel();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex DnsSubdomain();

    [GeneratedRegex(@"^v([0-9]{1,2})\.[0-9]{1,3}\.[0-9]{1,3}$")]
    private static partial Regex RedisVersion();

    // ── Views: the entities never leave this class ──

    private static RedisClusterView View(
        RedisCluster c, Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes, Dictionary<Guid, int> bindingCounts)
    {
        kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k);

        return new RedisClusterView(
            c.Id, c.Name, c.Namespace,
            c.KubernetesClusterId, k?.Name ?? "", k?.EnvironmentId ?? Guid.Empty, k?.EnvironmentName ?? "",
            c.RedisVersion, c.ClusterSize, c.StorageSize, c.StorageClass, c.PersistenceEnabled,
            c.PerAppUsers, c.Status.ToString(), c.LastError, bindingCounts.GetValueOrDefault(c.Id), c.CreatedAt);
    }

    /// <summary>
    /// A binding as an app sees it. On a Redis with per-app users it connects as its own user; on
    /// one without, as <c>default</c> with the admin password. Never the password itself.
    /// </summary>
    private static RedisBindingView View(CacheBinding b, RedisCluster cluster)
        => new(b.Id, cluster.Id, cluster.Name, b.AppDeploymentId, b.AppDeployment.Name,
            b.KubernetesSecretName, b.KeyPrefix, cluster.PerAppUsers ? RedisAcl.UsernameFor(b.Id) : "default",
            b.SyncEnabled, b.SyncPending, b.LastSyncedAt, b.CreatedAt);

    private static RedisLiveState Live(RedisClusterDetail d)
        => new(d.Phase, d.ReadyLeaders, d.ReadyFollowers,
            [.. d.Pods.Select(p => new RedisPodView(p.Name, p.Role, p.Status, p.Ready, p.Node, p.StartTime, p.Restarts))]);
}
