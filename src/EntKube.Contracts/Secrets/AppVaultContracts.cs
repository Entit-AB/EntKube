namespace EntKube.Contracts.Secrets;

/// <summary>How a change to an app's vault went.</summary>
public enum VaultOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>The app, environment, secret, version or cluster is not the tenant's, or not this app's.</summary>
    NotFound,

    /// <summary>It conflicts with what is already there; <see cref="AppSecretChange.Refusal"/> says what.</summary>
    Refused,

    /// <summary>What was asked for cannot be stored; <see cref="AppSecretChange.Refusal"/> says why.</summary>
    Invalid,
}

/// <summary>What kind of value an app secret holds.</summary>
public enum AppSecretKind
{
    /// <summary>One value.</summary>
    Opaque,

    /// <summary>A TLS certificate, with its key, CA and chain when it has them.</summary>
    Certificate,

    /// <summary>An OAuth/OIDC client registration and its secret.</summary>
    OAuthClient,
}

/// <summary>Where a secret is written in a cluster, and whether it is.</summary>
/// <param name="Enabled">Whether EntKube writes it on every sync. Off with a target is an observed secret.</param>
/// <param name="ClusterId">The cluster, or null.</param>
/// <param name="Namespace">The namespace, or null.</param>
/// <param name="SecretName">The Kubernetes Secret's name, or null.</param>
public sealed record AppSecretSyncView(bool Enabled, Guid? ClusterId, string? Namespace, string? SecretName);

/// <summary>What a stored certificate is, read from it. Never the key.</summary>
public sealed record AppSecretCertificateView(
    string Subject,
    string Issuer,
    DateTime NotBefore,
    DateTime NotAfter,
    IReadOnlyList<string> SubjectAlternativeNames,
    bool SelfSigned,
    bool Expired,
    bool ExpiringSoon);

/// <summary>What a stored OAuth client is. Never its secret.</summary>
/// <param name="DirectoryId">Entra's tenant id (its "Directory (tenant) ID"), never called a tenant so it is not read as EntKube's.</param>
public sealed record AppSecretOAuthClientView(
    string Provider,
    string? ClientId,
    string? Issuer,
    string? DirectoryId,
    string? Scopes,
    DateTime? ExpiresAt);

/// <summary>
/// One secret in an app's vault, as metadata.
///
/// <para>⚠️ <b>No value, on purpose, and no field that could hold one.</b> This crosses a module
/// boundary and leaves the process through the public API, where a token can write a secret but
/// never read it back. Revealing a value is a person's act on the page.</para>
/// </summary>
/// <param name="EnvironmentId">The one environment it belongs to, or null when it is shared by all of them.</param>
public sealed record AppSecretView(
    Guid Id,
    string Name,
    AppSecretKind Kind,
    Guid? EnvironmentId,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? UpdatedBy,
    DateTime? LastRefreshedFromClusterAt,
    AppSecretSyncView Sync,
    AppSecretCertificateView? Certificate,
    AppSecretOAuthClientView? OAuthClient);

/// <summary>An app's secrets. <paramref name="VaultInitialized"/> false means the tenant has no vault yet, so nothing can be stored.</summary>
public sealed record AppSecretList(bool VaultInitialized, IReadOnlyList<AppSecretView> Secrets);

/// <summary>One earlier value of a secret, without the value.</summary>
public sealed record AppSecretVersionView(Guid Id, int VersionNumber, DateTime CreatedAt, string? CreatedBy);

/// <summary>The answer to a change: the secret as it now is, or why there is none.</summary>
public sealed record AppSecretChange(VaultOutcome Outcome, AppSecretView? Secret, string? Refusal)
{
    public static AppSecretChange Done(AppSecretView secret) => new(VaultOutcome.Done, secret, null);

    public static AppSecretChange NotFound() => new(VaultOutcome.NotFound, null, null);

    public static AppSecretChange Refused(string why) => new(VaultOutcome.Refused, null, why);

    public static AppSecretChange Invalid(string why) => new(VaultOutcome.Invalid, null, why);
}

/// <summary>A plain value to store under a name.</summary>
public sealed record AppSecretValue(string Name, string Value, Guid? EnvironmentId);

/// <summary>A certificate to store under a name, in PEM.</summary>
public sealed record AppCertificateValue(
    string Name,
    Guid? EnvironmentId,
    string Certificate,
    string? PrivateKey,
    string? CaCertificate,
    string? Chain);

/// <summary>An OAuth client to store under a name. <paramref name="Provider"/> is a provider's name, such as <c>Entra</c>.</summary>
public sealed record AppOAuthClientValue(
    string Name,
    Guid? EnvironmentId,
    string Provider,
    string? ClientId,
    string? ClientSecret,
    string? DirectoryId,
    string? Issuer,
    string? Region,
    string? UserPoolId,
    string? Scopes,
    DateTime? ExpiresAt);

/// <summary>
/// Where to write a secret. <paramref name="Namespace"/> may be left out: the environment's locked
/// namespace is used, or else where the app is deployed on that cluster.
/// </summary>
public sealed record AppSecretSyncTarget(Guid ClusterId, string SecretName, string? Namespace);

/// <summary>What reading a secret back from its cluster found.</summary>
public enum AppSecretRefreshResult
{
    /// <summary>The cluster held a different value, and the vault now holds it.</summary>
    Updated,

    /// <summary>The vault already held what the cluster does.</summary>
    Unchanged,

    /// <summary>The Kubernetes Secret is not in the cluster.</summary>
    MissingInCluster,

    /// <summary>No cluster target is recorded, or the cluster cannot be reached.</summary>
    NoTarget,
}

/// <summary>A refresh's answer: <paramref name="Outcome"/> is NotFound when the secret is not this app's.</summary>
public sealed record AppSecretRefresh(VaultOutcome Outcome, AppSecretRefreshResult? Result, AppSecretView? Secret);

/// <summary>
/// An app's vault, for a caller that has no page: the Vault tab's secrets, certificates and OAuth
/// clients, their environment scope, their sync target and their history.
///
/// <para>Every method is asked by a tenant about one of its apps, and reaches only that app's own
/// secrets. A secret that is another app's, or no app's at all (a cluster's kubeconfig, a
/// component's credentials), is not found through it.</para>
/// </summary>
public interface IAppVaultOperations
{
    /// <summary>The app's secrets, or only those one environment sees. Null when the app or environment is not the tenant's.</summary>
    Task<AppSecretList?> ListAsync(Guid tenantId, Guid appId, Guid? environmentId, CancellationToken ct = default);

    /// <summary>A secret's earlier values, newest first. Null when it is not this app's.</summary>
    Task<IReadOnlyList<AppSecretVersionView>?> ListVersionsAsync(Guid tenantId, Guid appId, Guid secretId, CancellationToken ct = default);

    /// <summary>Store a value, or replace the one of that name in that scope; the old value is kept as a version.</summary>
    Task<AppSecretChange> SetSecretAsync(Guid tenantId, Guid appId, AppSecretValue value, string updatedBy, CancellationToken ct = default);

    /// <summary>Store a certificate, or replace the one of that name in that scope.</summary>
    Task<AppSecretChange> SetCertificateAsync(Guid tenantId, Guid appId, AppCertificateValue value, string updatedBy, CancellationToken ct = default);

    /// <summary>Store an OAuth client, or replace the one of that name in that scope.</summary>
    Task<AppSecretChange> SetOAuthClientAsync(Guid tenantId, Guid appId, AppOAuthClientValue value, string updatedBy, CancellationToken ct = default);

    /// <summary>Bind a secret to one environment, or share it with all of them (null).</summary>
    Task<AppSecretChange> ChangeScopeAsync(Guid tenantId, Guid appId, Guid secretId, Guid? environmentId, CancellationToken ct = default);

    /// <summary>Point a secret at a cluster, or stop writing it there (null).</summary>
    Task<AppSecretChange> ConfigureSyncAsync(Guid tenantId, Guid appId, Guid secretId, AppSecretSyncTarget? target, CancellationToken ct = default);

    /// <summary>Put back an earlier value; the current one is kept as a version.</summary>
    Task<AppSecretChange> RollbackAsync(Guid tenantId, Guid appId, Guid secretId, Guid versionId, string updatedBy, CancellationToken ct = default);

    /// <summary>Read the secret back from its cluster into the vault.</summary>
    Task<AppSecretRefresh> RefreshFromClusterAsync(Guid tenantId, Guid appId, Guid secretId, CancellationToken ct = default);

    /// <summary>Delete one of the app's secrets. A copy already written into a cluster stays there.</summary>
    Task<VaultOutcome> DeleteAsync(Guid tenantId, Guid appId, Guid secretId, CancellationToken ct = default);
}
