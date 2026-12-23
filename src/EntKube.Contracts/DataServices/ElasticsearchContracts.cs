namespace EntKube.Contracts.DataServices;

/// <summary>How a request about a tenant's Elasticsearch clusters ended.</summary>
public enum ElasticsearchOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such cluster, Kubernetes cluster, user, deployment or binding in this tenant, or one named
    /// through something it does not belong to. Another tenant's is answered the same.
    /// </summary>
    NotFound,

    /// <summary>
    /// The request itself is wrong: a name Kubernetes would not take, a quantity, a version, a topology
    /// Elasticsearch could not run, an access level that does not exist.
    /// </summary>
    Invalid,

    /// <summary>
    /// Well asked, but it clashes with what is there: a name taken, no operator, no way in, not enough
    /// room on the Kubernetes cluster, a user apps still connect as, a Secret another binding writes.
    /// </summary>
    Refused,

    /// <summary>It got past every check here, and the cluster or the service refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>One tier of nodes: how many, and what each is given.</summary>
/// <param name="Cpu">The CPU each node requests. There is no CPU limit, on purpose.</param>
/// <param name="Memory">Each node's memory, request and limit alike; the JVM heap is half of it, at most 31Gi.</param>
/// <param name="Storage">Each node's volume.</param>
public sealed record ElasticsearchTierView(int Count, string Cpu, string Memory, string Storage);

/// <summary>The cluster's Kibana, when it has one.</summary>
public sealed record ElasticsearchKibanaView(bool Enabled, int Count, string Cpu, string Memory);

/// <summary>
/// A tenant's Elasticsearch cluster as EntKube records it.
/// </summary>
/// <param name="Master">
/// The master-eligible nodes. With no hot, warm or cold tier they are the whole cluster: one node that
/// holds every role, and its storage is the data's.
/// </param>
/// <param name="Ingest">Dedicated ingest nodes; with none, the hot tier runs the ingest pipelines.</param>
/// <param name="Health">What Elasticsearch last said of itself: green, yellow or red.</param>
public sealed record ElasticsearchClusterView(
    Guid Id, string Name, string Namespace,
    Guid KubernetesClusterId, string KubernetesClusterName, Guid EnvironmentId, string EnvironmentName,
    string Version,
    ElasticsearchTierView Master, ElasticsearchTierView Hot, ElasticsearchTierView Warm, ElasticsearchTierView Cold,
    ElasticsearchTierView Ingest, string? StorageClass, ElasticsearchKibanaView Kibana,
    string Status, string? Health, string? LastError, int UserCount, int BindingCount, DateTime CreatedAt);

/// <summary>What the cluster's Kubernetes cluster says about it right now.</summary>
/// <param name="Ready">The operator reports the cluster Ready.</param>
/// <param name="Phase">In words, as the page shows it: ready with its health, starting with how many pods are up.</param>
public sealed record ElasticsearchLiveState(
    bool Ready, string? Health, string Phase, int AvailableNodes, int PodsReady, int PodsTotal, string? KibanaHealth);

/// <summary>
/// A user on the cluster: a role confined to one index pattern, and the user that holds it. Its
/// password is in a Secret in the cluster's namespace, and never leaves it through here.
/// </summary>
/// <param name="Access">Viewer (read), Writer (write and create indices) or Manager (everything on its indices).</param>
/// <param name="KibanaAccess">None, Read or All — Kibana sign-in, confined to <c>KibanaSpaceId</c> when one is named.</param>
/// <param name="CredentialsSecretName">The Secret in the cluster's namespace that holds the password.</param>
/// <param name="LastError">Why the last apply did not go through; null once it did.</param>
public sealed record ElasticsearchUserView(
    Guid Id, Guid ElasticsearchClusterId, string Username, string IndexPattern, string Access,
    string KibanaAccess, string? KibanaSpaceId, string CredentialsSecretName,
    DateTime? PasswordSetAt, DateTime? LastAppliedAt, string? LastError, DateTime CreatedAt);

/// <summary>
/// A deployment's binding to a cluster: the user it connects as, and the Secret in its namespace that
/// carries the endpoint, the user's credentials and the cluster's CA.
/// </summary>
/// <param name="LastSyncedAt">When the credentials last reached the app's Secret; null when they never have.</param>
public sealed record ElasticsearchBindingView(
    Guid Id, Guid ElasticsearchClusterId, string ElasticsearchClusterName, Guid DeploymentId, string DeploymentName,
    Guid UserId, string Username, string SecretName, bool SyncEnabled, DateTime? LastSyncedAt, DateTime CreatedAt);

/// <summary>
/// One cluster, its users, the apps bound to it and its live state. When the cluster cannot be read,
/// <c>Live</c> is null and <c>LiveError</c> says why; what EntKube recorded still answers.
/// </summary>
/// <param name="Endpoint">Where applications reach Elasticsearch, inside the Kubernetes cluster, over TLS.</param>
/// <param name="KibanaEndpoint">Where Kibana answers inside the Kubernetes cluster; null without Kibana.</param>
public sealed record ElasticsearchClusterDetailView(
    ElasticsearchClusterView Cluster, string Endpoint, string? KibanaEndpoint,
    IReadOnlyList<ElasticsearchUserView> Users, IReadOnlyList<ElasticsearchBindingView> Bindings,
    ElasticsearchLiveState? Live, string? LiveError);

/// <summary>A tier as asked for: anything not given is the form's default for that tier.</summary>
public sealed record NewElasticsearchTier(int? Count, string? Cpu, string? Memory, string? Storage);

/// <summary>Kibana as asked for: anything not given is the form's default.</summary>
public sealed record NewElasticsearchKibana(bool? Enabled, int? Count, string? Cpu, string? Memory);

/// <summary>
/// What a new cluster is to be, as the Search tab's form asks for it. Anything not given is the form's
/// default: namespace search, version 9.5.0, three masters and two hot nodes, no warm, cold or ingest
/// tier, and one Kibana.
/// </summary>
/// <param name="AllowMmap">
/// Lets Elasticsearch memory-map its files, which needs <c>vm.max_map_count</c> raised on the nodes;
/// true when not given, as on the page.
/// </param>
/// <param name="ZoneAware">Spreads each tier across the Kubernetes cluster's zones.</param>
/// <param name="AcknowledgeCapacity">
/// Creates it even though the Kubernetes cluster has not the room for it — right only when the cluster
/// is about to grow, such as an autoscaler that has not added the nodes yet.
/// </param>
public sealed record NewElasticsearchCluster(
    Guid KubernetesClusterId, string? Name, string? Namespace, string? Version, string? StorageClass,
    bool? AllowMmap, bool? ZoneAware,
    NewElasticsearchTier? Master, NewElasticsearchTier? Hot, NewElasticsearchTier? Warm, NewElasticsearchTier? Cold,
    NewElasticsearchTier? Ingest, NewElasticsearchKibana? Kibana, bool AcknowledgeCapacity);

/// <summary>A user to make on a cluster.</summary>
/// <param name="Access">Viewer, Writer or Manager.</param>
/// <param name="KibanaAccess">None, Read or All; None when not given.</param>
public sealed record NewElasticsearchUser(
    string? Username, string? IndexPattern, string? Access, string? KibanaAccess, string? KibanaSpaceId);

/// <summary>A user's access, all of it: what is not given goes back to none, as the form sends it.</summary>
public sealed record ElasticsearchUserAccess(string? IndexPattern, string? Access, string? KibanaAccess, string? KibanaSpaceId);

/// <summary>A binding to add: the cluster, the user the app connects as, and the Secret (elasticsearch when not given).</summary>
public sealed record NewElasticsearchBinding(Guid ElasticsearchClusterId, Guid UserId, string? SecretName);

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record ElasticsearchChange(ElasticsearchOutcome Outcome, string? Refusal)
{
    public static readonly ElasticsearchChange Done = new(ElasticsearchOutcome.Done, null);

    public static readonly ElasticsearchChange NotFound = new(ElasticsearchOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made or changed when it was done.</summary>
public sealed record ElasticsearchChange<T>(ElasticsearchOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly ElasticsearchChange<T> NotFound = new(ElasticsearchOutcome.NotFound, null, null);
}

/// <summary>
/// The Search tab's Elasticsearch clusters (ECK), their users and the apps bound to them, for a caller
/// that has no page.
///
/// <para>Every method takes the tenant first and answers <see cref="ElasticsearchOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. Nothing here returns a password: the <c>elastic</c>
/// superuser's and each user's stay in Secrets in the cluster, and only the Secrets' names come back.</para>
/// </summary>
public interface IElasticsearchOperations
{
    Task<IReadOnlyList<ElasticsearchClusterView>> ListClustersAsync(Guid tenantId, Guid? environmentId, CancellationToken ct = default);

    Task<ElasticsearchClusterDetailView?> GetClusterAsync(Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct = default);

    Task<ElasticsearchChange<ElasticsearchClusterView>> CreateClusterAsync(
        Guid tenantId, NewElasticsearchCluster cluster, CancellationToken ct = default);

    /// <summary>Deletes a cluster with every index in it, its Kibana, its users and its apps' bindings.</summary>
    Task<ElasticsearchChange> DeleteClusterAsync(Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct = default);

    /// <summary>The cluster's users, or null when the cluster is not the tenant's.</summary>
    Task<IReadOnlyList<ElasticsearchUserView>?> ListUsersAsync(Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct = default);

    Task<ElasticsearchChange<ElasticsearchUserView>> CreateUserAsync(
        Guid tenantId, Guid elasticsearchClusterId, NewElasticsearchUser user, CancellationToken ct = default);

    /// <summary>Changes a user's access, which is shown as made only once Elasticsearch has it.</summary>
    Task<ElasticsearchChange<ElasticsearchUserView>> SetUserAccessAsync(
        Guid tenantId, Guid elasticsearchClusterId, Guid userId, ElasticsearchUserAccess access, CancellationToken ct = default);

    /// <summary>Puts a user and its role on Elasticsearch again, as EntKube records them.</summary>
    Task<ElasticsearchChange> ApplyUserAsync(Guid tenantId, Guid elasticsearchClusterId, Guid userId, CancellationToken ct = default);

    /// <summary>Takes a user off Elasticsearch; refused while apps connect as it, and kept when it cannot be taken off.</summary>
    Task<ElasticsearchChange> DeleteUserAsync(Guid tenantId, Guid elasticsearchClusterId, Guid userId, CancellationToken ct = default);

    /// <summary>The deployment's Elasticsearch bindings, or null when the deployment is not the tenant's.</summary>
    Task<IReadOnlyList<ElasticsearchBindingView>?> ListBindingsAsync(Guid tenantId, Guid deploymentId, CancellationToken ct = default);

    Task<ElasticsearchChange<ElasticsearchBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewElasticsearchBinding binding, CancellationToken ct = default);

    Task<ElasticsearchChange> RemoveBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);

    Task<ElasticsearchChange> SyncBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);
}
