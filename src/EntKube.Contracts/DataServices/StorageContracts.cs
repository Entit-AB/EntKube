namespace EntKube.Contracts.DataServices;

/// <summary>How a request about a tenant's storage ended.</summary>
public enum StorageOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such link, binding, deployment, environment, OpenStack connection or CubeFS in this tenant,
    /// or one named through something it does not belong to. Another tenant's is answered the same.
    /// </summary>
    NotFound,

    /// <summary>
    /// The request itself is wrong: a bucket name S3 would not take, a Secret name Kubernetes would
    /// not take, an origin or a method CORS has no place for, a policy that is not a JSON object.
    /// </summary>
    Invalid,

    /// <summary>
    /// Well asked, but it clashes with what is there: a link apps are still bound to, a bucket
    /// EntKube does not manage, a link that is not Cleura's, no way into the cluster, a Secret another
    /// binding writes.
    /// </summary>
    Refused,

    /// <summary>It got past every check here, and the object store, OpenStack, the cluster or the service refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>
/// A storage link: a bucket (or an Azure container) EntKube knows of, where it is, and how many
/// apps and components are bound to it. Its keys are in the vault and never leave it through here.
/// </summary>
/// <param name="Provider">CleuraS3, CubeFS, AwsS3, AzureStorage, or MinIO for a link registered before MinIO was retired.</param>
/// <param name="ComponentId">The CubeFS (or MinIO) component on a cluster that serves the bucket; null for a cloud's.</param>
/// <param name="OpenStackConnectionId">The OpenStack connection a Cleura link's bucket and keys are managed through.</param>
/// <param name="BindingCount">Every binding the link has, apps' and components' alike — what deleting it waits for.</param>
public sealed record StorageLinkView(
    Guid Id, string Name, string Provider, Guid EnvironmentId, string EnvironmentName,
    string? Endpoint, string? BucketName, string? Region, Guid? ComponentId, Guid? OpenStackConnectionId,
    string? Notes, int BindingCount, DateTime CreatedAt);

/// <summary>
/// A deployment's binding to a storage link: the Secret in the deployment's namespace that the link's
/// endpoint, bucket, region and keys are written into, as STORAGE_* keys.
/// </summary>
/// <param name="LastSyncedAt">When the keys last reached the app's Secret; null when they never have.</param>
public sealed record StorageBindingView(
    Guid Id, Guid StorageLinkId, string StorageLinkName, string Provider,
    Guid DeploymentId, string DeploymentName, Guid AppId, string AppName, string Namespace,
    string SecretName, bool SyncEnabled, DateTime? LastSyncedAt, DateTime CreatedAt);

/// <summary>One link and the apps bound to it.</summary>
/// <param name="ComponentBindingCount">How many cluster components are bound to it too; those are not listed here.</param>
public sealed record StorageLinkDetailView(StorageLinkView Link, IReadOnlyList<StorageBindingView> Bindings, int ComponentBindingCount);

/// <summary>A bucket the object store lists for a link's keys (or, for Cleura, its OpenStack project).</summary>
public sealed record StorageBucketView(string Name, DateTime? CreatedAt);

/// <summary>One CORS rule on a bucket: which web origins may call it, with which methods and headers, and for how long a browser may remember the answer.</summary>
public sealed record StorageCorsRuleView(
    IReadOnlyList<string> AllowedOrigins, IReadOnlyList<string> AllowedMethods, IReadOnlyList<string> AllowedHeaders, int MaxAgeSeconds);

/// <summary>A bucket's CORS rules; none when it has no CORS configuration.</summary>
public sealed record StorageCorsView(IReadOnlyList<StorageCorsRuleView> Rules);

/// <summary>A bucket's policy, the JSON document as the object store holds it; null when it has none. A policy is not a secret.</summary>
public sealed record StoragePolicyView(string? Policy);

/// <summary>
/// An AWS S3 or Azure Storage bucket to register, with the keys EntKube is to use for it. The keys
/// go into the vault and are never answered.
/// </summary>
/// <param name="Provider">AwsS3 or AzureStorage. A Cleura or CubeFS bucket is made, not registered.</param>
public sealed record NewStorageLink(
    Guid EnvironmentId, string? Provider, string? Name, string? Endpoint, string? BucketName, string? Region,
    string? AccessKey, string? SecretKey, string? Notes);

/// <summary>A Cleura bucket to make through one of the tenant's OpenStack connections.</summary>
/// <param name="Name">What the link is called; the bucket's name when not given.</param>
public sealed record NewCleuraBucket(
    Guid EnvironmentId, Guid OpenStackConnectionId, string? BucketName, string? Name, string? Notes);

/// <summary>
/// A bucket to make on a CubeFS object gateway, as a CubeFS user whose keys are given. The keys go
/// into the vault and are never answered.
/// </summary>
/// <param name="ComponentId">The installed CubeFS component whose gateway makes the bucket.</param>
/// <param name="Endpoint">The gateway's Service inside the cluster, such as http://objectnode.cubefs-system.svc.cluster.local:17410.</param>
public sealed record NewCubeFsBucket(
    Guid EnvironmentId, Guid ComponentId, string? BucketName, string? Endpoint, string? AccessKey, string? SecretKey,
    string? Name, string? Notes);

/// <summary>One CORS rule as asked for; what is left out takes the page's default.</summary>
public sealed record StorageCorsRule(
    IReadOnlyList<string>? AllowedOrigins, IReadOnlyList<string>? AllowedMethods, IReadOnlyList<string>? AllowedHeaders, int? MaxAgeSeconds);

/// <summary>A binding to add: the link, and the Secret its keys go into (storage when not given).</summary>
public sealed record NewStorageBinding(Guid StorageLinkId, string? SecretName);

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record StorageChange(StorageOutcome Outcome, string? Refusal)
{
    public static readonly StorageChange Done = new(StorageOutcome.Done, null);

    public static readonly StorageChange NotFound = new(StorageOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made, changed or read when it was done.</summary>
public sealed record StorageChange<T>(StorageOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly StorageChange<T> NotFound = new(StorageOutcome.NotFound, null, null);
}

/// <summary>
/// The Storage tab's links and an app's storage bindings, for a caller that has no page.
///
/// <para>Every method takes the tenant first and answers <see cref="StorageOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. Nothing here returns a key: a link's access key and
/// secret key stay in the vault, and reach an app only as the Secret a binding names.</para>
/// </summary>
public interface IStorageOperations
{
    Task<IReadOnlyList<StorageLinkView>> ListLinksAsync(Guid tenantId, Guid? environmentId, CancellationToken ct = default);

    Task<StorageLinkDetailView?> GetLinkAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    /// <summary>The buckets the object store lists for the link, asked now.</summary>
    Task<StorageChange<IReadOnlyList<StorageBucketView>>> ListBucketsAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    Task<StorageChange<StorageCorsView>> GetCorsAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    /// <summary>Replaces the bucket's CORS rules; an empty list removes them all.</summary>
    Task<StorageChange> SetCorsAsync(Guid tenantId, Guid storageLinkId, IReadOnlyList<StorageCorsRule>? rules, CancellationToken ct = default);

    Task<StorageChange<StoragePolicyView>> GetPolicyAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    /// <summary>Replaces the bucket's policy; null or blank removes it.</summary>
    Task<StorageChange> SetPolicyAsync(Guid tenantId, Guid storageLinkId, string? policy, CancellationToken ct = default);

    /// <summary>Replaces a Cleura link's keys with new ones; the old ones stop working.</summary>
    Task<StorageChange> RotateCredentialsAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    Task<StorageChange<StorageLinkView>> CreateLinkAsync(Guid tenantId, NewStorageLink link, CancellationToken ct = default);

    Task<StorageChange<StorageLinkView>> CreateCleuraBucketAsync(Guid tenantId, NewCleuraBucket bucket, CancellationToken ct = default);

    Task<StorageChange<StorageLinkView>> CreateCubeFsBucketAsync(Guid tenantId, NewCubeFsBucket bucket, CancellationToken ct = default);

    /// <summary>Forgets a link and its keys; the bucket stays. Refused while anything is bound to it.</summary>
    Task<StorageChange> DeleteLinkAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    /// <summary>Deletes a Cleura bucket with every object in it, and its link. Refused while anything is bound to it.</summary>
    Task<StorageChange> DeleteCleuraBucketAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    /// <summary>The deployment's storage bindings, or null when the deployment is not the tenant's.</summary>
    Task<IReadOnlyList<StorageBindingView>?> ListBindingsAsync(Guid tenantId, Guid deploymentId, CancellationToken ct = default);

    Task<StorageChange<StorageBindingView>> AddBindingAsync(Guid tenantId, Guid deploymentId, NewStorageBinding binding, CancellationToken ct = default);

    Task<StorageChange> RemoveBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);

    Task<StorageChange> SyncBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default);
}
