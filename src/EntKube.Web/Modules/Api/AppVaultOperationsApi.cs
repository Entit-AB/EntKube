using System.Text.RegularExpressions;
using EntKube.Contracts.Delivery;
using EntKube.Contracts.Secrets;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Secrets' implementation of <see cref="IAppVaultOperations"/>: an app's Vault tab, for a caller
/// that has no page.
///
/// <para>The story: an agent asks to rotate shop's database password, or to write it into
/// production's cluster. First we make sure the app is the tenant's, and that any secret it names
/// is <b>that app's own</b> — <see cref="VaultService"/> finds a secret by id and tenant alone, so
/// without this a token could reach another app's secret, a cluster's kubeconfig or a component's
/// credentials through any app it can name. Then we ask the questions the page asks before it
/// writes: is the environment the tenant's, would this name turn one kind of secret into another,
/// is the cluster in one of the app's environments, which namespace does governance lock. What is
/// left is the service's own work.</para>
///
/// <para>⚠️ Nothing here returns a value. <see cref="AppSecretView"/> has no field that could hold
/// one, and the certificate and OAuth metadata are read through the same helpers the page uses for
/// its badges, which leave the key and the client secret behind.</para>
/// </summary>
public sealed partial class AppVaultOperationsApi(
    IDbContextFactory<SecretsDbContext> dbFactory,
    VaultService vault,
    IDeliveryApi delivery) : IAppVaultOperations
{
    // ── Reading ──

    public async Task<AppSecretList?> ListAsync(Guid tenantId, Guid appId, Guid? environmentId, CancellationToken ct = default)
    {
        // A foreign app, or a foreign environment, is not found — not an empty list, which would
        // read as "this app has no secrets".
        if (!await AppIsTenantsAsync(tenantId, appId, ct)
            || (environmentId is { } env && !await EnvironmentIsTenantsAsync(tenantId, env, ct)))
        {
            return null;
        }

        bool initialized = await vault.GetVaultAsync(tenantId, ct) is not null;

        // In one environment, the page shows that environment's secrets and the shared ones, and
        // never another environment's. Without one, it shows them all.
        List<VaultSecret> secrets = environmentId is { } scoped
            ? await vault.GetAppSecretsForEnvironmentAsync(tenantId, appId, scoped, ct)
            : await vault.GetAppSecretsAsync(tenantId, appId, ct);

        List<AppSecretView> views = [];

        foreach (VaultSecret secret in secrets)
        {
            views.Add(await ViewAsync(tenantId, secret, ct));
        }

        return new AppSecretList(initialized, views);
    }

    public async Task<IReadOnlyList<AppSecretVersionView>?> ListVersionsAsync(
        Guid tenantId, Guid appId, Guid secretId, CancellationToken ct = default)
    {
        if (await FindOwnAsync(tenantId, appId, secretId, ct) is null)
        {
            return null;
        }

        List<VaultSecretVersion> versions = await vault.GetSecretVersionsAsync(tenantId, secretId, ct);

        return [.. versions.Select(v => new AppSecretVersionView(v.Id, v.VersionNumber, v.CreatedAt, v.CreatedBy))];
    }

    // ── Writing values ──

    public async Task<AppSecretChange> SetSecretAsync(
        Guid tenantId, Guid appId, AppSecretValue value, string updatedBy, CancellationToken ct = default)
    {
        string name = value.Name?.Trim() ?? "";
        string secretValue = value.Value?.Trim() ?? "";

        // Where it would go, then whether it may go there, then whether it is storable at all.
        if (await WhyNotWritableAsync(tenantId, appId, value.EnvironmentId, name, AppSecretKind.Opaque, ct) is { } refusal)
        {
            return refusal;
        }

        if (secretValue.Length == 0)
        {
            return AppSecretChange.Invalid("A value is required.");
        }

        VaultSecret stored = await vault.SetAppSecretAsync(
            tenantId, appId, name, secretValue, ct, value.EnvironmentId, updatedBy);

        return AppSecretChange.Done(await ViewAsync(tenantId, stored, ct));
    }

    public async Task<AppSecretChange> SetCertificateAsync(
        Guid tenantId, Guid appId, AppCertificateValue value, string updatedBy, CancellationToken ct = default)
    {
        string name = value.Name?.Trim() ?? "";

        if (await WhyNotWritableAsync(tenantId, appId, value.EnvironmentId, name, AppSecretKind.Certificate, ct) is { } refusal)
        {
            return refusal;
        }

        // The service validates the PEM — that the certificate parses, and that the key belongs to
        // it — and its message is the one the page shows.
        CertificateBundle bundle = new()
        {
            Certificate = value.Certificate,
            PrivateKey = value.PrivateKey,
            CaCertificate = value.CaCertificate,
            Chain = value.Chain,
        };

        (bool ok, string? error) = await vault.SetAppCertificateAsync(
            tenantId, appId, name, bundle, value.EnvironmentId, updatedBy, ct);

        if (!ok)
        {
            return AppSecretChange.Invalid(error ?? "The certificate could not be stored.");
        }

        return AppSecretChange.Done(await ViewAsync(tenantId, await FindByNameAsync(tenantId, appId, value.EnvironmentId, name, ct), ct));
    }

    public async Task<AppSecretChange> SetOAuthClientAsync(
        Guid tenantId, Guid appId, AppOAuthClientValue value, string updatedBy, CancellationToken ct = default)
    {
        string name = value.Name?.Trim() ?? "";

        if (await WhyNotWritableAsync(tenantId, appId, value.EnvironmentId, name, AppSecretKind.OAuthClient, ct) is { } refusal)
        {
            return refusal;
        }

        // A provider by its name only. Enum.TryParse would also take "7", which is no provider, and
        // "Entra,Google", which it adds up into a third.
        string? providerName = Enum.GetNames<OAuthProvider>()
            .FirstOrDefault(n => string.Equals(n, value.Provider?.Trim(), StringComparison.OrdinalIgnoreCase));

        if (providerName is null)
        {
            return AppSecretChange.Invalid(
                $"'{value.Provider}' is not a provider. Use one of: {string.Join(", ", Enum.GetNames<OAuthProvider>())}.");
        }

        OAuthProvider provider = Enum.Parse<OAuthProvider>(providerName);

        OAuthClientBundle bundle = new()
        {
            Provider = provider,
            ClientId = value.ClientId,
            ClientSecret = value.ClientSecret,
            TenantId = value.DirectoryTenantId,
            Issuer = value.Issuer,
            Region = value.Region,
            UserPoolId = value.UserPoolId,
            Scopes = value.Scopes,
            ExpiresAt = value.ExpiresAt,
        };

        // The service refuses what the provider cannot work without (a client secret always, a
        // directory tenant for Entra, an issuer for Cognito), in the page's words.
        (bool ok, string? error) = await vault.SetAppOAuthClientAsync(
            tenantId, appId, name, bundle, value.EnvironmentId, updatedBy, ct);

        if (!ok)
        {
            return AppSecretChange.Invalid(error ?? "The OAuth client could not be stored.");
        }

        return AppSecretChange.Done(await ViewAsync(tenantId, await FindByNameAsync(tenantId, appId, value.EnvironmentId, name, ct), ct));
    }

    // ── Scope ──

    public async Task<AppSecretChange> ChangeScopeAsync(
        Guid tenantId, Guid appId, Guid secretId, Guid? environmentId, CancellationToken ct = default)
    {
        if (await FindOwnAsync(tenantId, appId, secretId, ct) is null
            || (environmentId is { } env && !await EnvironmentIsTenantsAsync(tenantId, env, ct)))
        {
            return AppSecretChange.NotFound();
        }

        // The service refuses a move to where the secret already is, or onto another secret of the
        // same name — and drops a sync target the new environment's clusters could not take.
        (bool ok, string? reason) = await vault.ChangeAppSecretScopeAsync(tenantId, secretId, environmentId, ct);

        if (!ok)
        {
            return AppSecretChange.Refused(reason ?? "The scope could not be changed.");
        }

        return AppSecretChange.Done(await ViewAsync(tenantId, (await FindOwnAsync(tenantId, appId, secretId, ct))!, ct));
    }

    // ── Sync target ──

    public async Task<AppSecretChange> ConfigureSyncAsync(
        Guid tenantId, Guid appId, Guid secretId, AppSecretSyncTarget? target, CancellationToken ct = default)
    {
        VaultSecret? secret = await FindOwnAsync(tenantId, appId, secretId, ct);

        if (secret is null)
        {
            return AppSecretChange.NotFound();
        }

        // Turning sync off forgets the target, as the page's switch does. What was written into
        // the cluster stays there.
        if (target is null)
        {
            await vault.ConfigureKubernetesSyncAsync(tenantId, secretId, syncEnabled: false, secretName: null, ns: null, ct);
            return AppSecretChange.Done(await ViewAsync(tenantId, (await FindOwnAsync(tenantId, appId, secretId, ct))!, ct));
        }

        // The cluster must be the tenant's. The service records whatever cluster id it is given.
        KubernetesCluster? cluster = await ClusterAsync(tenantId, target.ClusterId, ct);

        if (cluster is null)
        {
            return AppSecretChange.NotFound();
        }

        string secretName = target.SecretName?.Trim() ?? "";

        if (!KubernetesName().IsMatch(secretName) || secretName.Length > 253)
        {
            return AppSecretChange.Invalid(
                $"'{secretName}' is not a Kubernetes Secret name: lower-case letters, digits, '-' and '.', starting and ending with a letter or digit.");
        }

        // The page offers only the clusters of the app's environments. A cluster elsewhere is the
        // tenant's but not a place this app runs.
        IReadOnlyList<AppEnvironmentLink> links = await delivery.GetAppEnvironmentsAsync(tenantId, appId, ct);
        AppEnvironmentLink? link = links.FirstOrDefault(l => l.EnvironmentId == cluster.EnvironmentId);

        if (link is null)
        {
            return AppSecretChange.Invalid(
                $"Cluster '{cluster.Name}' is in an environment the app is not linked to. Link the app to that environment first.");
        }

        // A secret bound to one environment is only ever written into that environment's clusters:
        // the sync itself refuses the pair, so it is refused here, before it is stored.
        if (secret.EnvironmentId is { } bound && bound != cluster.EnvironmentId)
        {
            return AppSecretChange.Invalid(
                $"'{secret.Name}' belongs to another environment than cluster '{cluster.Name}'. Share it, or move it to that environment, first.");
        }

        // The namespace: governance's lock wins and cannot be argued with; without one, where the
        // app is deployed on that cluster; without that, the caller must say.
        string? requested = string.IsNullOrWhiteSpace(target.Namespace) ? null : target.Namespace.Trim();
        string? ns;

        if (link.Namespace is { } locked)
        {
            if (requested is not null && requested != locked)
            {
                return AppSecretChange.Invalid(
                    $"The environment locks the app's namespace to '{locked}'. Leave the namespace out, or send '{locked}'.");
            }

            ns = locked;
        }
        else
        {
            ns = requested ?? (await delivery.GetDeploymentsForAppEnvironmentAsync(tenantId, appId, cluster.EnvironmentId, ct))
                .FirstOrDefault(d => d.ClusterId == cluster.Id)?.Namespace;
        }

        if (ns is null)
        {
            return AppSecretChange.Invalid($"Say which namespace: the app has no deployment on cluster '{cluster.Name}'.");
        }

        if (!KubernetesLabel().IsMatch(ns) || ns.Length > 63)
        {
            return AppSecretChange.Invalid($"'{ns}' is not a namespace name.");
        }

        // An observed secret — one that already names a live target, with EntKube not writing it —
        // adopts the cluster's current value before EntKube starts writing, as the page does, so
        // the next sync does not put back an older one.
        bool wasObserved = !secret.SyncToKubernetes
            && secret.KubernetesClusterId is not null
            && !string.IsNullOrEmpty(secret.KubernetesSecretName);

        await vault.ConfigureKubernetesSyncAsync(tenantId, secretId, syncEnabled: true, secretName, ns, ct, cluster.Id);

        if (wasObserved)
        {
            await vault.RefreshAppSecretFromClusterAsync(tenantId, secretId, ct);
        }

        return AppSecretChange.Done(await ViewAsync(tenantId, (await FindOwnAsync(tenantId, appId, secretId, ct))!, ct));
    }

    // ── History and the cluster ──

    public async Task<AppSecretChange> RollbackAsync(
        Guid tenantId, Guid appId, Guid secretId, Guid versionId, string updatedBy, CancellationToken ct = default)
    {
        if (await FindOwnAsync(tenantId, appId, secretId, ct) is null)
        {
            return AppSecretChange.NotFound();
        }

        // The service matches the version to this secret, so another secret's version is not found.
        if (!await vault.RollbackToVersionAsync(tenantId, secretId, versionId, updatedBy, ct))
        {
            return AppSecretChange.NotFound();
        }

        return AppSecretChange.Done(await ViewAsync(tenantId, (await FindOwnAsync(tenantId, appId, secretId, ct))!, ct));
    }

    public async Task<AppSecretRefresh> RefreshFromClusterAsync(
        Guid tenantId, Guid appId, Guid secretId, CancellationToken ct = default)
    {
        if (await FindOwnAsync(tenantId, appId, secretId, ct) is null)
        {
            return new AppSecretRefresh(VaultOutcome.NotFound, null, null);
        }

        VaultService.ClusterRefreshResult result = await vault.RefreshAppSecretFromClusterAsync(tenantId, secretId, ct);

        AppSecretRefreshResult answer = result switch
        {
            VaultService.ClusterRefreshResult.Updated => AppSecretRefreshResult.Updated,
            VaultService.ClusterRefreshResult.Unchanged => AppSecretRefreshResult.Unchanged,
            VaultService.ClusterRefreshResult.NotFound => AppSecretRefreshResult.MissingInCluster,
            _ => AppSecretRefreshResult.NoTarget,
        };

        AppSecretView view = await ViewAsync(tenantId, (await FindOwnAsync(tenantId, appId, secretId, ct))!, ct);

        return new AppSecretRefresh(VaultOutcome.Done, answer, view);
    }

    // ── Deleting ──

    public async Task<VaultOutcome> DeleteAsync(Guid tenantId, Guid appId, Guid secretId, CancellationToken ct = default)
    {
        // Only the app's own. The service deletes by id and tenant, so this is where naming a
        // kubeconfig or another app's secret through this app is stopped.
        //
        // The page also asks CanDeleteSecretAsync, which protects a storage link's credentials
        // while a binding syncs them. Those are never an app's secret (they carry a storage link
        // and no app), so for anything this method can reach it always answers yes.
        if (await FindOwnAsync(tenantId, appId, secretId, ct) is null)
        {
            return VaultOutcome.NotFound;
        }

        return await vault.DeleteSecretAsync(tenantId, secretId, ct) ? VaultOutcome.Done : VaultOutcome.NotFound;
    }

    // ── The questions every route asks ──

    /// <summary>
    /// Whether a value of <paramref name="kind"/> may be stored under <paramref name="name"/>, and
    /// if not, the answer to give. Null means go ahead.
    /// </summary>
    private async Task<AppSecretChange?> WhyNotWritableAsync(
        Guid tenantId, Guid appId, Guid? environmentId, string name, AppSecretKind kind, CancellationToken ct)
    {
        if (!await AppIsTenantsAsync(tenantId, appId, ct)
            || (environmentId is { } env && !await EnvironmentIsTenantsAsync(tenantId, env, ct)))
        {
            return AppSecretChange.NotFound();
        }

        // The name becomes a key in a Kubernetes Secret when it is synced, so it is held to that
        // rule here rather than refused by the cluster later.
        if (!SecretKey().IsMatch(name) || name.Length > 253)
        {
            return AppSecretChange.Invalid(
                $"'{name}' cannot be a secret's name: use letters, digits, '-', '_' and '.'.");
        }

        if (await vault.GetVaultAsync(tenantId, ct) is null)
        {
            return AppSecretChange.Refused("The tenant's vault is not initialized. Initialize it on the Vault page first.");
        }

        // ⚠️ The service upserts by name and, for certificates and OAuth clients, changes the kind
        // of whatever it finds. A password quietly becoming a certificate — or a certificate being
        // overwritten with a plain string while still marked a certificate — is refused instead.
        VaultSecret? existing = await FindByNameOrNullAsync(tenantId, appId, environmentId, name, ct);

        if (existing is not null && KindOf(existing) != kind)
        {
            return AppSecretChange.Refused(
                $"'{name}' is already a {KindOf(existing)} in this scope. Delete it first, or use another name.");
        }

        return null;
    }

    private async Task<bool> AppIsTenantsAsync(Guid tenantId, Guid appId, CancellationToken ct) =>
        await delivery.GetAppAsync(tenantId, appId, ct) is not null;

    private async Task<bool> EnvironmentIsTenantsAsync(Guid tenantId, Guid environmentId, CancellationToken ct)
    {
        await using SecretsDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Environments.AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);
    }

    private async Task<KubernetesCluster?> ClusterAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        await using SecretsDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KubernetesClusters.FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>The secret, when it is this app's own in this tenant's vault; otherwise null.</summary>
    private async Task<VaultSecret?> FindOwnAsync(Guid tenantId, Guid appId, Guid secretId, CancellationToken ct)
    {
        await using SecretsDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.VaultSecrets.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == secretId && s.AppId == appId && s.Vault.TenantId == tenantId, ct);
    }

    private async Task<VaultSecret?> FindByNameOrNullAsync(
        Guid tenantId, Guid appId, Guid? environmentId, string name, CancellationToken ct)
    {
        await using SecretsDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.VaultSecrets.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Vault.TenantId == tenantId && s.AppId == appId
                && s.EnvironmentId == environmentId && s.Name == name, ct);
    }

    private async Task<VaultSecret> FindByNameAsync(
        Guid tenantId, Guid appId, Guid? environmentId, string name, CancellationToken ct) =>
        await FindByNameOrNullAsync(tenantId, appId, environmentId, name, ct)
            ?? throw new InvalidOperationException($"'{name}' was stored and then not found.");

    private static AppSecretKind KindOf(VaultSecret secret) => secret.SecretType switch
    {
        VaultSecretType.Opaque => AppSecretKind.Opaque,
        VaultSecretType.Certificate => AppSecretKind.Certificate,
        VaultSecretType.OAuthClient => AppSecretKind.OAuthClient,
        _ => throw new InvalidOperationException(
            $"Secret {secret.Id} is an app's secret of kind {secret.SecretType}, which no app secret is."),
    };

    /// <summary>The secret as metadata, with what its certificate or OAuth client says about itself.</summary>
    private async Task<AppSecretView> ViewAsync(Guid tenantId, VaultSecret secret, CancellationToken ct)
    {
        AppSecretKind kind = KindOf(secret);
        AppSecretCertificateView? certificate = null;
        AppSecretOAuthClientView? oauth = null;

        if (kind == AppSecretKind.Certificate
            && await vault.GetCertificateInfoByIdAsync(tenantId, secret.Id, ct) is { } info)
        {
            certificate = new AppSecretCertificateView(
                info.Subject, info.Issuer, info.NotBefore, info.NotAfter,
                info.SubjectAlternativeNames, info.IsSelfSigned, info.IsExpired, info.ExpiringSoon);
        }

        if (kind == AppSecretKind.OAuthClient
            && await vault.GetOAuthClientInfoByIdAsync(tenantId, secret.Id, ct) is { } client)
        {
            oauth = new AppSecretOAuthClientView(
                client.Provider.ToString(), client.ClientId, client.Issuer, client.TenantId, client.Scopes, client.ExpiresAt);
        }

        return new AppSecretView(
            secret.Id, secret.Name, kind, secret.EnvironmentId,
            secret.CreatedAt, secret.UpdatedAt, secret.UpdatedBy, secret.LastRefreshedFromClusterAt,
            new AppSecretSyncView(secret.SyncToKubernetes, secret.KubernetesClusterId, secret.KubernetesNamespace, secret.KubernetesSecretName),
            certificate, oauth);
    }

    /// <summary>A key in a Kubernetes Secret's data.</summary>
    [GeneratedRegex("^[-._a-zA-Z0-9]+$")]
    private static partial Regex SecretKey();

    /// <summary>A DNS subdomain: what a Kubernetes Secret may be called.</summary>
    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex KubernetesName();

    /// <summary>A DNS label: what a namespace may be called.</summary>
    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$")]
    private static partial Regex KubernetesLabel();
}
