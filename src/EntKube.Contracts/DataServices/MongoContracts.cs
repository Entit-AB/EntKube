namespace EntKube.Contracts.DataServices;

/// <summary>How a request about a tenant's MongoDB clusters ended.</summary>
public enum MongoOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such cluster, database, storage link, deployment or binding in this tenant, or one named
    /// through a cluster or deployment it does not belong to. Another tenant's is answered the same.
    /// </summary>
    NotFound,

    /// <summary>The request itself is wrong: a name MongoDB or Kubernetes would not take, a size, a version.</summary>
    Invalid,

    /// <summary>Well asked, but it clashes with what is there: a name taken, no operator, a cluster EntKube only adopted.</summary>
    Refused,

    /// <summary>It got past every check here, and the cluster or the service refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>One database in a MongoDB cluster: who owns it, and the Secret its credentials are delivered in.</summary>
/// <param name="CredentialsSecretName">
/// The Secret in the cluster's namespace that holds HOST, PORT, DATABASE, USERNAME, PASSWORD and CONNECTION_STRING.
/// </param>
public sealed record MongoDatabaseView(
    Guid Id, string Name, string Owner, string Status, string CredentialsSecretName, DateTime CreatedAt);

/// <summary>A tenant's MongoDB cluster as EntKube records it.</summary>
/// <param name="IsExternal">
/// Adopted, not created here: it is unregistered rather than deleted, and its databases are
/// registered rather than created.
/// </param>
/// <param name="BackupConfigured">Whether it has a storage link to keep backups in.</param>
public sealed record MongoClusterView(
    Guid Id, string Name, string Namespace,
    Guid KubernetesClusterId, string KubernetesClusterName, Guid EnvironmentId, string EnvironmentName,
    string MongoVersion, int Members, string StorageSize,
    string? CpuRequest, string? CpuLimit, string? MemoryRequest, string? MemoryLimit,
    Guid? StorageLinkId, bool BackupConfigured, string? BackupSchedule, int RetentionDays, int MaxBackups,
    bool IsExternal, string Status, string? LastError, int DatabaseCount, DateTime CreatedAt);

/// <summary>One member's pod, as Kubernetes reports it.</summary>
public sealed record MongoPodView(string Name, string Status, bool Ready, string? Node, DateTime? StartTime, int Restarts);

/// <summary>What the replica set says about itself right now.</summary>
public sealed record MongoLiveState(string Phase, string? Message, int ReadyMembers, string? Version, IReadOnlyList<MongoPodView> Pods);

/// <summary>
/// One cluster, its databases, and its live state. When the cluster cannot be read, <c>Live</c> is
/// null and <c>LiveError</c> says why; what EntKube recorded still answers.
/// </summary>
/// <param name="Host">The Service applications connect to, inside the cluster.</param>
public sealed record MongoClusterDetailView(
    MongoClusterView Cluster, string Host, IReadOnlyList<MongoDatabaseView> Databases,
    MongoLiveState? Live, string? LiveError);

/// <summary>A deployment's binding to a MongoDB database: the Secret in its namespace that carries the credentials.</summary>
public sealed record MongoBindingView(
    Guid Id, Guid DatabaseId, string DatabaseName, Guid MongoClusterId, string MongoClusterName,
    string SecretName, bool SyncEnabled, DateTime? LastSyncedAt, DateTime CreatedAt);

/// <summary>
/// One backup of a MongoDB cluster: a Job that dumped it and uploaded the archive to its bucket.
/// <c>Type</c> is OnDemand or Scheduled; <c>Status</c> is Running, Completed or Failed.
/// </summary>
public sealed record MongoBackupView(
    Guid Id, string Name, string Type, string Status, DateTime StartedAt, DateTime? CompletedAt);

/// <summary>
/// The scheduled-backup CronJob as the cluster holds it. A stored schedule only means EntKube intends
/// one; this is what fires. <c>Problem</c> says in plain words what is wrong, when anything is.
/// </summary>
public sealed record MongoBackupScheduleView(
    bool Exists, string? AppliedSchedule, bool Suspended,
    DateTime? LastScheduleTime, DateTime? LastSuccessfulTime, int ActiveJobs, string? Problem);

/// <summary>What a cleanup removed, and the number of completed backups it keeps.</summary>
public sealed record MongoBackupCleanup(int Removed, int Limit);

/// <summary>What a new MongoDB cluster is to be, as the Databases tab's form asks for it.</summary>
/// <param name="Members">1, 3 or 5; 3 when not given.</param>
/// <param name="MongoVersion">6.x to 8.x, as X.Y.Z or X.Y; 8.3.2 when not given.</param>
/// <param name="StorageSize">A Kubernetes quantity; 10Gi when not given.</param>
/// <param name="StorageLinkId">Where backups go. Without one the cluster has no scheduled backups.</param>
/// <param name="BackupSchedule">A cron, five fields or six with seconds first. Needs a storage link.</param>
public sealed record NewMongoCluster(
    Guid KubernetesClusterId, string? Name, string? Namespace, int? Members, string? MongoVersion,
    string? StorageSize, Guid? StorageLinkId, string? BackupSchedule, int? RetentionDays, int? MaxBackups);

/// <summary>
/// A change of size. What is not sent stays as it is; an empty value removes that request or limit.
/// Storage only grows.
/// </summary>
public sealed record MongoResize(
    string? StorageSize, string? CpuRequest, string? CpuLimit, string? MemoryRequest, string? MemoryLimit);

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record MongoChange(MongoOutcome Outcome, string? Refusal)
{
    public static readonly MongoChange Done = new(MongoOutcome.Done, null);

    public static readonly MongoChange NotFound = new(MongoOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made or changed when it was done.</summary>
public sealed record MongoChange<T>(MongoOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly MongoChange<T> NotFound = new(MongoOutcome.NotFound, null, null);
}

/// <summary>
/// A binding stored, and whether its credentials reached the deployment's namespace yet. A binding
/// is kept when that first delivery fails, as on the page; syncing the database's credentials
/// delivers them later.
/// </summary>
public sealed record MongoBindingAdded(MongoBindingView Binding, bool Delivered, string? DeliveryError);

/// <summary>
/// The Databases tab's MongoDB clusters, for a caller that has no page.
///
/// <para>Every method takes the tenant first and answers <see cref="MongoOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. Nothing here returns a password or a connection
/// string: credentials go from the vault into Secrets, and only the Secrets' names come back.</para>
/// </summary>
public interface IMongoOperations
{
    Task<IReadOnlyList<MongoClusterView>> ListClustersAsync(Guid tenantId, Guid? environmentId, CancellationToken ct = default);

    Task<MongoClusterDetailView?> GetClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    Task<MongoChange<MongoClusterView>> CreateClusterAsync(Guid tenantId, NewMongoCluster cluster, CancellationToken ct = default);

    /// <summary>Adopts a replica set already running on one of the tenant's Kubernetes clusters.</summary>
    Task<MongoChange<MongoClusterView>> ImportClusterAsync(
        Guid tenantId, Guid kubernetesClusterId, string name, string @namespace, CancellationToken ct = default);

    Task<MongoChange> DeleteClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    Task<MongoChange> UnregisterClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    Task<MongoChange> RestartClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    Task<MongoChange<MongoClusterView>> ResizeClusterAsync(
        Guid tenantId, Guid mongoClusterId, MongoResize resize, CancellationToken ct = default);

    Task<MongoChange<MongoDatabaseView>> CreateDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, string name, CancellationToken ct = default);

    /// <summary>Records a database that already exists on an adopted cluster; nothing runs on the server.</summary>
    Task<MongoChange<MongoDatabaseView>> RegisterDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, string name, string? owner, CancellationToken ct = default);

    Task<MongoChange> DeleteDatabaseAsync(Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default);

    /// <summary>Forgets a database of an adopted cluster; nothing runs on the server.</summary>
    Task<MongoChange> UnregisterDatabaseAsync(Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default);

    Task<MongoChange> SyncCredentialsAsync(Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default);

    /// <summary>
    /// Gives a database's owner a new password in place, stores it, and delivers it to the cluster's
    /// namespace and every bound deployment. Refused on an adopted cluster.
    /// </summary>
    Task<MongoChange> RotatePasswordAsync(Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default);

    // Backups.

    /// <summary>
    /// Every backup EntKube knows of, newest first, after reading the cluster's backup Jobs;
    /// refused when they cannot be read. Nothing is deleted by reading.
    /// </summary>
    Task<MongoChange<IReadOnlyList<MongoBackupView>>> ListBackupsAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    /// <summary>What the cluster's scheduled-backup CronJob is doing, or what is wrong with it.</summary>
    Task<MongoChange<MongoBackupScheduleView>> GetBackupScheduleAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    /// <summary>Starts a backup to the cluster's bucket; refused without one.</summary>
    Task<MongoChange<MongoBackupView>> BackUpAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    /// <summary>
    /// What is not sent stays as it is; an empty <paramref name="schedule"/> stops scheduled backups.
    /// </summary>
    Task<MongoChange<MongoClusterView>> SetBackupSettingsAsync(
        Guid tenantId, Guid mongoClusterId, string? schedule, int? retentionDays, int? maxBackups, CancellationToken ct = default);

    /// <summary>Removes the oldest completed backup Jobs beyond the cluster's maximum.</summary>
    Task<MongoChange<MongoBackupCleanup>> CleanUpBackupsAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default);

    /// <summary>The deployment's MongoDB bindings, or null when the deployment is not the tenant's.</summary>
    Task<IReadOnlyList<MongoBindingView>?> ListBindingsAsync(Guid tenantId, Guid deploymentId, CancellationToken ct = default);

    Task<MongoChange<MongoBindingAdded>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, Guid databaseId, string secretName, CancellationToken ct = default);

    Task<MongoChange> RemoveBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);
}
