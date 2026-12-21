namespace EntKube.Contracts.DataServices;

/// <summary>How a request about a tenant's Postgres clusters ended.</summary>
public enum PostgresOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such cluster, database, storage link, deployment or binding in this tenant — or one named
    /// through a cluster or deployment it does not belong to. Another tenant's is answered the same.
    /// </summary>
    NotFound,

    /// <summary>The request itself is wrong: a name Postgres or Kubernetes would not take, a size, a version.</summary>
    Invalid,

    /// <summary>Well asked, but it clashes with what is there: a name taken, no operator, a cluster EntKube cannot reach.</summary>
    Refused,

    /// <summary>It got past every check here, and the cluster or the service refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>One database in a Postgres cluster: who owns it, and the Secret its credentials are delivered in.</summary>
/// <param name="CredentialsSecretName">The Secret in the cluster's namespace that holds HOST, PORT, DATABASE, USERNAME and PASSWORD.</param>
public sealed record PostgresDatabaseView(
    Guid Id, string Name, string Owner, string Status, string CredentialsSecretName, DateTime CreatedAt);

/// <summary>A tenant's Postgres cluster as EntKube records it.</summary>
/// <param name="IsExternal">Adopted, not created here: it can be unregistered, and is not deleted through EntKube.</param>
/// <param name="BackupConfigured">Whether it has a storage link to archive WAL and keep backups in.</param>
public sealed record PostgresClusterView(
    Guid Id, string Name, string Namespace,
    Guid KubernetesClusterId, string KubernetesClusterName, Guid EnvironmentId, string EnvironmentName,
    string PostgresVersion, int Instances, string StorageSize,
    Guid? StorageLinkId, bool BackupConfigured, string? BackupSchedule, int RetentionDays, int MaxBackups,
    bool IsExternal, string Status, string? LastError, int DatabaseCount, DateTime CreatedAt);

/// <summary>One of the cluster's pods, as Kubernetes reports it.</summary>
public sealed record PostgresPodView(
    string Name, string Role, string Status, bool Ready, string? Node, DateTime? StartTime,
    long? ReplicationLagBytes, int Restarts);

/// <summary>One of the cluster's volume claims: what was asked for and what the volume has.</summary>
public sealed record PostgresVolumeView(
    string ClaimName, string Role, string? Instance, string? Requested, string? Capacity,
    string? StorageClass, string? Resizing);

/// <summary>
/// The storage the cluster actually has, read from it. <c>EffectiveSize</c> is the size EntKube
/// treats as current: the larger of the spec and every data claim's request.
/// </summary>
public sealed record PostgresStorageView(
    string? SpecSize, string? WalSpecSize, string? StorageClass, bool ResizeInUseVolumes,
    bool? AllowVolumeExpansion, string? EffectiveSize, IReadOnlyList<PostgresVolumeView> Volumes);

/// <summary>
/// What the cluster says about itself right now.
/// </summary>
/// <param name="ConfigurationDrift"><c>Matches</c>, <c>Differs</c> (re-apply to put it right) or <c>Unknown</c>.</param>
public sealed record PostgresLiveState(
    string Phase, int ReadyInstances, string? CurrentPrimary, int? CurrentTimeline, long ReplicationLagBytes,
    IReadOnlyList<PostgresPodView> Pods, string ConfigurationDrift, string? ConfigurationDriftText,
    PostgresStorageView? Storage);

/// <summary>
/// One cluster, its databases, and its live state. When the cluster cannot be read, <c>Live</c> is
/// null and <c>LiveError</c> says why; what EntKube recorded still answers.
/// </summary>
/// <param name="Host">The read-write Service applications connect to, inside the cluster.</param>
public sealed record PostgresClusterDetail(
    PostgresClusterView Cluster, string Host, IReadOnlyList<PostgresDatabaseView> Databases,
    PostgresLiveState? Live, string? LiveError);

/// <summary>A deployment's binding to a Postgres database: the Secret in its namespace that carries the credentials.</summary>
public sealed record PostgresBindingView(
    Guid Id, Guid DatabaseId, string DatabaseName, Guid PostgresClusterId, string PostgresClusterName,
    string SecretName, bool SyncEnabled, DateTime? LastSyncedAt, DateTime CreatedAt);

/// <summary>What a new Postgres cluster is to be, as the Databases tab's form asks for it.</summary>
/// <param name="Instances">1 to 3; 3 when not given.</param>
/// <param name="PostgresVersion">14 to 18; 18 when not given.</param>
/// <param name="StorageSize">A Kubernetes quantity; 10Gi when not given.</param>
/// <param name="StorageLinkId">Where WAL and backups go. Without one the cluster has no backups.</param>
/// <param name="BackupSchedule">A six-field cron (seconds first). Ignored without a storage link.</param>
public sealed record NewPostgresCluster(
    Guid KubernetesClusterId, string? Name, string? Namespace, int? Instances, string? PostgresVersion,
    string? StorageSize, Guid? StorageLinkId, string? BackupSchedule, int? RetentionDays, int? MaxBackups);

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record PostgresChange(PostgresOutcome Outcome, string? Refusal)
{
    public static readonly PostgresChange Done = new(PostgresOutcome.Done, null);

    public static readonly PostgresChange NotFound = new(PostgresOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made or changed when it was done.</summary>
public sealed record PostgresChange<T>(PostgresOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly PostgresChange<T> NotFound = new(PostgresOutcome.NotFound, null, null);
}

/// <summary>
/// A binding stored, and whether its credentials reached the deployment's namespace yet. A binding
/// is kept when that first delivery fails, as on the page; syncing the database's credentials
/// delivers them later.
/// </summary>
public sealed record PostgresBindingAdded(PostgresBindingView Binding, bool Delivered, string? DeliveryError);

/// <summary>
/// One backup of a Postgres cluster, as Kubernetes holds it. <c>BackupId</c> is Barman's name for
/// it, known once the backup has run, and is what a restore from this particular backup names.
/// </summary>
public sealed record PostgresBackupView(
    string Name, string Type, string Status, DateTime StartedAt, DateTime? CompletedAt, string? BackupId);

/// <summary>What a cleanup removed, and the number of completed backups it keeps.</summary>
public sealed record PostgresBackupCleanup(int Removed, int Limit);

/// <summary>
/// A restore into a new cluster beside the source. With neither a time nor a backup named it
/// recovers to the latest point the archive holds; with <c>TargetTime</c>, to that moment; with
/// <c>BackupId</c>, from that backup.
/// </summary>
public sealed record PostgresRestore(string? Name, DateTimeOffset? TargetTime, string? BackupId);

/// <summary>
/// A return of the running cluster, under its own name, to one earlier moment: <c>TargetTime</c>,
/// or the moment the completed backup <c>BackupId</c> finished. Exactly one of the two is named.
/// </summary>
public sealed record PostgresRestoreInPlace(DateTimeOffset? TargetTime, string? BackupId);

/// <summary>
/// The Databases tab's Postgres clusters, for a caller that has no page.
///
/// <para>Every method takes the tenant first and answers <see cref="PostgresOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. Nothing here returns a password: credentials go
/// from the vault into Secrets, and only the Secrets' names come back.</para>
/// </summary>
public interface IPostgresOperations
{
    Task<IReadOnlyList<PostgresClusterView>> ListClustersAsync(Guid tenantId, Guid? environmentId, CancellationToken ct = default);

    Task<PostgresClusterDetail?> GetClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    Task<PostgresChange<PostgresClusterView>> CreateClusterAsync(Guid tenantId, NewPostgresCluster cluster, CancellationToken ct = default);

    Task<PostgresChange<PostgresClusterView>> ImportClusterAsync(
        Guid tenantId, Guid kubernetesClusterId, string name, string @namespace, CancellationToken ct = default);

    Task<PostgresChange> DeleteClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    Task<PostgresChange> UnregisterClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    Task<PostgresChange<PostgresStorageView>> ExpandStorageAsync(
        Guid tenantId, Guid postgresClusterId, string size, CancellationToken ct = default);

    Task<PostgresChange> RestartClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    /// <summary>Re-applies the cluster's configuration; the value is what Kubernetes said.</summary>
    Task<PostgresChange<string>> ReapplyClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    Task<PostgresChange<PostgresDatabaseView>> CreateDatabaseAsync(
        Guid tenantId, Guid postgresClusterId, string name, CancellationToken ct = default);

    Task<PostgresChange<PostgresDatabaseView>> ImportDatabaseAsync(
        Guid tenantId, Guid postgresClusterId, string name, string owner, string password, CancellationToken ct = default);

    Task<PostgresChange> DeleteDatabaseAsync(Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct = default);

    Task<PostgresChange> RotatePasswordAsync(Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct = default);

    Task<PostgresChange> SyncCredentialsAsync(Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct = default);

    /// <summary>The deployment's Postgres bindings, or null when the deployment is not the tenant's.</summary>
    Task<IReadOnlyList<PostgresBindingView>?> ListBindingsAsync(Guid tenantId, Guid deploymentId, CancellationToken ct = default);

    Task<PostgresChange<PostgresBindingAdded>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, Guid databaseId, string secretName, CancellationToken ct = default);

    Task<PostgresChange> RemoveBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);

    // Backups, restore and upgrades.

    /// <summary>Every backup the cluster has, newest first; refused when the cluster cannot be asked.</summary>
    Task<PostgresChange<IReadOnlyList<PostgresBackupView>>> ListBackupsAsync(
        Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    Task<PostgresChange<PostgresBackupView>> BackUpAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    /// <summary>
    /// What is not sent stays as it is; an empty <paramref name="schedule"/> removes the schedule.
    /// </summary>
    Task<PostgresChange<PostgresClusterView>> SetBackupSettingsAsync(
        Guid tenantId, Guid postgresClusterId, string? schedule, int? retentionDays, int? maxBackups, CancellationToken ct = default);

    Task<PostgresChange<PostgresBackupCleanup>> CleanUpBackupsAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default);

    /// <summary>The value is the new cluster, restoring beside the source.</summary>
    Task<PostgresChange<PostgresClusterView>> RestoreAsync(
        Guid tenantId, Guid postgresClusterId, PostgresRestore restore, CancellationToken ct = default);

    /// <summary>A rolling upgrade within the cluster's major version.</summary>
    Task<PostgresChange<PostgresClusterView>> UpgradeAsync(
        Guid tenantId, Guid postgresClusterId, string version, CancellationToken ct = default);

    /// <summary>
    /// An upgrade to a later major version, in place: the cluster is offline while pg_upgrade runs
    /// on its own volumes. Refused without a completed backup from the last 24 hours to go back to,
    /// unless <paramref name="withoutRecentBackup"/> says to go ahead without one.
    /// </summary>
    Task<PostgresChange<PostgresClusterView>> MajorUpgradeAsync(
        Guid tenantId, Guid postgresClusterId, string version, bool withoutRecentBackup, CancellationToken ct = default);

    /// <summary>
    /// The running cluster deleted and recovered, under its own name, to an earlier moment. The value
    /// is the cluster, Restoring until it is up; everything written after the moment is gone.
    /// </summary>
    Task<PostgresChange<PostgresClusterView>> RestoreInPlaceAsync(
        Guid tenantId, Guid postgresClusterId, PostgresRestoreInPlace restore, CancellationToken ct = default);
}
