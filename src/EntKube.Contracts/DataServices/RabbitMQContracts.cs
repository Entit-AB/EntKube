namespace EntKube.Contracts.DataServices;

/// <summary>How a request about a tenant's RabbitMQ brokers ended.</summary>
public enum RabbitMQOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such broker, Kubernetes cluster, deployment or binding in this tenant, or a binding named
    /// through a deployment it does not belong to. Another tenant's is answered the same.
    /// </summary>
    NotFound,

    /// <summary>The request itself is wrong: a name Kubernetes would not take, a size, a version, a vhost.</summary>
    Invalid,

    /// <summary>
    /// Well asked, but it clashes with what is there: a name taken, no operator, no way in, a Secret
    /// another binding writes, apps still bound to a broker EntKube would only forget.
    /// </summary>
    Refused,

    /// <summary>It got past every check here, and the cluster or the service refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>A tenant's RabbitMQ broker as EntKube records it.</summary>
/// <param name="ManagedByEntKube">
/// True for a broker EntKube made through the RabbitMQ Cluster Operator; false for one adopted from a
/// Helm chart or made by hand, which EntKube reads and binds apps to but does not change or delete.
/// </param>
public sealed record RabbitMQClusterView(
    Guid Id, string Name, string Namespace,
    Guid KubernetesClusterId, string KubernetesClusterName, Guid EnvironmentId, string EnvironmentName,
    string RabbitMQVersion, int Replicas, string StorageSize, string? StorageClass, bool ManagedByEntKube,
    string Status, string? LastError, int BindingCount, DateTime CreatedAt);

/// <summary>What the broker's cluster says about it right now.</summary>
/// <param name="Available">The broker is serving.</param>
/// <param name="AllReplicasReady">Every replica is ready; false while a restart or scale-up is under way.</param>
public sealed record RabbitMQLiveState(bool Available, bool AllReplicasReady, int ReadyReplicas);

/// <summary>
/// A deployment's binding to a broker: the vhost it may use, the queue and exchange it is told
/// about, the Secret in its namespace that carries the credentials, and the user it connects as.
/// </summary>
/// <param name="Username">The binding's own user on the broker, with full rights on its vhost.</param>
/// <param name="LastSyncedAt">When the credentials last reached the app's Secret.</param>
public sealed record RabbitMQBindingView(
    Guid Id, Guid RabbitMQClusterId, string RabbitMQClusterName, Guid DeploymentId, string DeploymentName,
    string Vhost, string? Queue, string? Exchange, string SecretName, string Username,
    bool SyncEnabled, DateTime? LastSyncedAt, DateTime CreatedAt);

/// <summary>
/// One broker, the apps bound to it, and its live state. When the cluster cannot be read,
/// <c>Live</c> is null and <c>LiveError</c> says why; what EntKube recorded still answers.
/// </summary>
/// <param name="Host">The AMQP Service applications connect to, inside the Kubernetes cluster.</param>
public sealed record RabbitMQClusterDetailView(
    RabbitMQClusterView Cluster, string Host, int Port, IReadOnlyList<RabbitMQBindingView> Bindings,
    RabbitMQLiveState? Live, string? LiveError);

/// <summary>What a new broker is to be, as the Messaging tab's form asks for it.</summary>
/// <param name="Namespace">rabbitmq when not given.</param>
/// <param name="RabbitMQVersion">A RabbitMQ 3 or 4 image version such as 3.13; 3.13 when not given.</param>
/// <param name="Replicas">1 to 9; 3 when not given.</param>
/// <param name="StorageSize">A Kubernetes quantity per replica; 10Gi when not given.</param>
public sealed record NewRabbitMQCluster(
    Guid KubernetesClusterId, string? Name, string? Namespace, string? RabbitMQVersion, int? Replicas,
    string? StorageSize, string? StorageClass);

/// <summary>A binding to add: the broker, the vhost (/ when not given), an optional queue and exchange, and the Secret.</summary>
public sealed record NewRabbitMQBinding(Guid RabbitMQClusterId, string? Vhost, string? Queue, string? Exchange, string? SecretName);

/// <summary>
/// A broker removed from EntKube. <c>BrokerDeleted</c> is false for one EntKube only adopted: its
/// record is gone and the broker keeps running, as its Helm release owns it.
/// </summary>
public sealed record RabbitMQClusterRemoved(bool BrokerDeleted);

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record RabbitMQChange(RabbitMQOutcome Outcome, string? Refusal)
{
    public static readonly RabbitMQChange Done = new(RabbitMQOutcome.Done, null);

    public static readonly RabbitMQChange NotFound = new(RabbitMQOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made or changed when it was done.</summary>
public sealed record RabbitMQChange<T>(RabbitMQOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly RabbitMQChange<T> NotFound = new(RabbitMQOutcome.NotFound, null, null);
}

/// <summary>
/// The Messaging tab's RabbitMQ brokers and the apps bound to them, for a caller that has no page.
///
/// <para>Every method takes the tenant first and answers <see cref="RabbitMQOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. Nothing here returns a password: the broker's admin
/// password and each app's own stay in the vault and in Secrets, and only the Secrets' names and the
/// users come back.</para>
/// </summary>
public interface IRabbitMQOperations
{
    Task<IReadOnlyList<RabbitMQClusterView>> ListClustersAsync(Guid tenantId, Guid? environmentId, CancellationToken ct = default);

    Task<RabbitMQClusterDetailView?> GetClusterAsync(Guid tenantId, Guid rabbitMQClusterId, CancellationToken ct = default);

    Task<RabbitMQChange<RabbitMQClusterView>> CreateClusterAsync(Guid tenantId, NewRabbitMQCluster cluster, CancellationToken ct = default);

    /// <summary>
    /// Deletes a broker EntKube made, with everything in it; forgets one it only adopted, which keeps
    /// running. An adopted broker with apps still bound is refused: their users would stay on it.
    /// </summary>
    Task<RabbitMQChange<RabbitMQClusterRemoved>> DeleteClusterAsync(Guid tenantId, Guid rabbitMQClusterId, CancellationToken ct = default);

    /// <summary>The deployment's RabbitMQ bindings, or null when the deployment is not the tenant's.</summary>
    Task<IReadOnlyList<RabbitMQBindingView>?> ListBindingsAsync(Guid tenantId, Guid deploymentId, CancellationToken ct = default);

    /// <summary>
    /// Binds a broker to a deployment: the app gets a user of its own on the vhost and its credentials
    /// in a Secret. A binding whose first sync fails is not kept.
    /// </summary>
    Task<RabbitMQChange<RabbitMQBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewRabbitMQBinding binding, CancellationToken ct = default);

    /// <summary>
    /// Unbinds: the app's user comes off the broker first, and the binding is kept when it cannot.
    /// </summary>
    Task<RabbitMQChange> RemoveBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);

    Task<RabbitMQChange> SyncBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);
}
