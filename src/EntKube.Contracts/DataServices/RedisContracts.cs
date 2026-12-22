namespace EntKube.Contracts.DataServices;

/// <summary>How a request about a tenant's Redis clusters ended.</summary>
public enum RedisOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such Redis, Kubernetes cluster, deployment or binding in this tenant, or a binding named
    /// through a deployment it does not belong to. Another tenant's is answered the same.
    /// </summary>
    NotFound,

    /// <summary>The request itself is wrong: a name Kubernetes would not take, a size, a version, a key prefix.</summary>
    Invalid,

    /// <summary>Well asked, but it clashes with what is there: a name taken, no operator, a Redis too old, no way in.</summary>
    Refused,

    /// <summary>It got past every check here, and the cluster or the service refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>A tenant's Redis cluster as EntKube records it.</summary>
/// <param name="ClusterSize">How many shards; each has a leader and a follower.</param>
/// <param name="PerAppUsers">
/// Whether every app bound to it gets a Redis user of its own, confined to its key prefix, rather
/// than the cluster's admin password.
/// </param>
public sealed record RedisClusterView(
    Guid Id, string Name, string Namespace,
    Guid KubernetesClusterId, string KubernetesClusterName, Guid EnvironmentId, string EnvironmentName,
    string RedisVersion, int ClusterSize, string StorageSize, string? StorageClass, bool PersistenceEnabled,
    bool PerAppUsers, string Status, string? LastError, int BindingCount, DateTime CreatedAt);

/// <summary>One leader's or follower's pod, as Kubernetes reports it.</summary>
public sealed record RedisPodView(
    string Name, string Role, string Status, bool Ready, string? Node, DateTime? StartTime, int Restarts);

/// <summary>What the operator says about the Redis right now.</summary>
public sealed record RedisLiveState(string Phase, int ReadyLeaders, int ReadyFollowers, IReadOnlyList<RedisPodView> Pods);

/// <summary>
/// A deployment's binding to a Redis: the Secret in its namespace that carries the credentials, the
/// user it connects as, and the key prefix that user is confined to (null for all keys).
/// </summary>
/// <param name="Username">
/// The binding's own user on a Redis with per-app users; <c>default</c>, the admin user, on one without.
/// </param>
/// <param name="SyncPending">A key prefix was changed and has not reached the app's Secret yet.</param>
public sealed record RedisBindingView(
    Guid Id, Guid RedisClusterId, string RedisClusterName, Guid DeploymentId, string DeploymentName,
    string SecretName, string? KeyPrefix, string Username,
    bool SyncEnabled, bool SyncPending, DateTime? LastSyncedAt, DateTime CreatedAt);

/// <summary>
/// One Redis, the apps bound to it, and its live state. When the cluster cannot be read,
/// <c>Live</c> is null and <c>LiveError</c> says why; what EntKube recorded still answers.
/// </summary>
/// <param name="Host">The Service applications connect to, inside the Kubernetes cluster.</param>
public sealed record RedisClusterDetailView(
    RedisClusterView Cluster, string Host, int Port, IReadOnlyList<RedisBindingView> Bindings,
    RedisLiveState? Live, string? LiveError);

/// <summary>What a new Redis cluster is to be, as the Cache tab's form asks for it.</summary>
/// <param name="ClusterSize">3 to 9 shards; 3 when not given.</param>
/// <param name="RedisVersion">An image tag such as v7.0.15, Redis 6 or later; v7.0.15 when not given.</param>
/// <param name="StorageSize">A Kubernetes quantity per node; 1Gi when not given.</param>
/// <param name="PersistenceEnabled">Whether each node keeps its data on a volume; true when not given.</param>
public sealed record NewRedisCluster(
    Guid KubernetesClusterId, string? Name, string? Namespace, int? ClusterSize, string? RedisVersion,
    string? StorageSize, string? StorageClass, bool? PersistenceEnabled);

/// <summary>
/// A binding to add. <c>KeyPrefix</c> confines the app's user to its own keys; without one, and
/// without <c>AllKeys</c>, a prefix is made from the app's and deployment's names, as on the page.
/// </summary>
public sealed record NewRedisBinding(Guid RedisClusterId, string? SecretName, string? KeyPrefix, bool AllKeys);

/// <summary>
/// A binding removed. <c>Warning</c> says what could not be taken back: credentials left in the app's
/// Secret, or an admin password the app was once given and still knows.
/// </summary>
public sealed record RedisBindingRemoved(string? Warning);

/// <summary>A switch to per-app users: how many apps moved to their own user, and why the others did not yet.</summary>
public sealed record RedisPerAppUsersSwitch(int Moved, IReadOnlyList<string> NotYetMoved);

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record RedisChange(RedisOutcome Outcome, string? Refusal)
{
    public static readonly RedisChange Done = new(RedisOutcome.Done, null);

    public static readonly RedisChange NotFound = new(RedisOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made or changed when it was done.</summary>
public sealed record RedisChange<T>(RedisOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly RedisChange<T> NotFound = new(RedisOutcome.NotFound, null, null);
}

/// <summary>
/// The Cache tab's Redis clusters, for a caller that has no page.
///
/// <para>Every method takes the tenant first and answers <see cref="RedisOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. Nothing here returns a password: the admin password
/// and each app's own go from the vault into Secrets, and only the Secrets' names come back.</para>
/// </summary>
public interface IRedisOperations
{
    Task<IReadOnlyList<RedisClusterView>> ListClustersAsync(Guid tenantId, Guid? environmentId, CancellationToken ct = default);

    Task<RedisClusterDetailView?> GetClusterAsync(Guid tenantId, Guid redisClusterId, CancellationToken ct = default);

    Task<RedisChange<RedisClusterView>> CreateClusterAsync(Guid tenantId, NewRedisCluster cluster, CancellationToken ct = default);

    Task<RedisChange> DeleteClusterAsync(Guid tenantId, Guid redisClusterId, CancellationToken ct = default);

    /// <summary>
    /// Gives every app bound to an older Redis a user of its own. Its pods restart one at a time;
    /// apps keep working on the admin password until each is moved.
    /// </summary>
    Task<RedisChange<RedisPerAppUsersSwitch>> SwitchToPerAppUsersAsync(Guid tenantId, Guid redisClusterId, CancellationToken ct = default);

    /// <summary>The deployment's Redis bindings, or null when the deployment is not the tenant's.</summary>
    Task<IReadOnlyList<RedisBindingView>?> ListBindingsAsync(Guid tenantId, Guid deploymentId, CancellationToken ct = default);

    /// <summary>
    /// Binds a Redis to a deployment and delivers the credentials. A binding whose first delivery
    /// fails is not kept.
    /// </summary>
    Task<RedisChange<RedisBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewRedisBinding binding, CancellationToken ct = default);

    Task<RedisChange<RedisBindingRemoved>> RemoveBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);

    Task<RedisChange> SyncBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);

    /// <summary>
    /// Confines a binding's user to a new key prefix, or to none with <paramref name="allKeys"/>. The
    /// prefix is saved first; when the app cannot be synced yet, the refusal says it is saved.
    /// </summary>
    Task<RedisChange<RedisBindingView>> SetKeyPrefixAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, string? keyPrefix, bool allKeys, CancellationToken ct = default);
}
