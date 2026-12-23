using System.Text.Json;
using System.Text.RegularExpressions;
using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Data services' implementation of <see cref="IStorageOperations"/>: the Storage tab's links and an
/// app's storage bindings, for a caller that has no page.
///
/// <para>The story: an agent asks for something done with a bucket. First we make sure everything it
/// names belongs to the tenant: the link, the environment, the OpenStack connection, the CubeFS, the
/// deployment and the Kubernetes cluster it runs on. A binding is reached only through its own
/// deployment, and only when its link is the tenant's too. Anything else is "not found", exactly as
/// another tenant's would be.</para>
///
/// <para>Then we check the request the way the tab's form does, because <see cref="StorageService"/>
/// trusts its form, and more strictly where a value leaves EntKube: a bucket name goes to the object
/// store, a Secret name to Kubernetes, an origin into a CORS rule, a gateway URL into the request that
/// carries a CubeFS user's keys. Then what would clash: a bucket EntKube does not manage, a link that
/// is not Cleura's, a link something is still bound to, a Secret another binding writes, no way into
/// the cluster. Only then does the service act, and if it, the object store or OpenStack refuses, the
/// refusal comes back with its reason.</para>
///
/// <para>Nothing here hands out a key. A link's access key and secret key go into the vault, and
/// reach an app only as the Secret a binding names; no view carries either.</para>
/// </summary>
public sealed partial class StorageOperationsApi(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    StorageService storage,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    EntKube.Contracts.Delivery.IDeliveryApi delivery) : IStorageOperations
{
    /// <summary>The Secret a binding writes into when the caller names none.</summary>
    private const string DefaultSecretName = "storage";

    /// <summary>The CubeFS chart's namespace, which the service assumes too when a component names none.</summary>
    private const string DefaultCubeFsNamespace = "cubefs-system";

    private const int MaxNameLength = 200;

    private const int MaxNotesLength = 1000;

    private const int MaxKeyLength = 1024;

    /// <summary>More rules than anyone writes by hand; the page itself sends one.</summary>
    private const int MaxCorsRules = 10;

    private const int MaxCorsOrigins = 100;

    /// <summary>A day: browsers cap how long they remember a preflight at less than this anyway.</summary>
    private const int MaxCorsAgeSeconds = 86400;

    /// <summary>S3's own limit on a bucket policy.</summary>
    private const int MaxPolicyLength = 20 * 1024;

    /// <summary>What CORS on S3 takes, and the page offers: OPTIONS is the preflight itself, not a method to allow.</summary>
    private static readonly string[] CorsMethods = ["GET", "PUT", "POST", "DELETE", "HEAD"];

    /// <summary>The page's defaults for a rule, used for whatever a caller leaves out.</summary>
    private static readonly string[] DefaultCorsMethods = ["GET", "PUT", "POST", "DELETE"];

    private static readonly string[] DefaultCorsHeaders = ["*"];

    private const int DefaultCorsAgeSeconds = 3600;

    // ── Reading ──

    public async Task<IReadOnlyList<StorageLinkView>> ListLinksAsync(
        Guid tenantId, Guid? environmentId, CancellationToken ct = default)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<StorageLink> links = await db.StorageLinks.AsNoTracking()
            .Where(l => l.TenantId == tenantId && (environmentId == null || l.EnvironmentId == environmentId))
            .ToListAsync(ct);

        Dictionary<Guid, string> environments = await EnvironmentNamesAsync(db, tenantId, ct);
        Dictionary<Guid, int> bindings = await BindingCountsAsync(db, tenantId, ct);

        return [.. links
            .OrderBy(l => l.Provider.ToString(), StringComparer.Ordinal)
            .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Select(l => View(l, environments, bindings))];
    }

    public async Task<StorageLinkDetailView?> GetLinkAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return null;
        }

        // The apps bound to it, each on a deployment of the tenant's own; and how many components,
        // which are counted rather than listed.
        IReadOnlyList<StorageBindingView> bindings = await BindingsAsync(tenantId, b => b.StorageLinkId == storageLinkId, ct);

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        int components = await db.StorageBindings.CountAsync(b => b.StorageLinkId == storageLinkId && b.ComponentId != null, ct);

        return new StorageLinkDetailView(await ViewOfAsync(tenantId, link, ct), bindings, components);
    }

    public async Task<IReadOnlyList<StorageBindingView>?> ListBindingsAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        if (await FindDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        return await BindingsAsync(tenantId, b => b.AppDeploymentId == deploymentId, ct);
    }

    // ── What the object store says ──

    public async Task<StorageChange<IReadOnlyList<StorageBucketView>>> ListBucketsAsync(
        Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange<IReadOnlyList<StorageBucketView>>.NotFound;
        }

        if (WhyNotManaged(link, needsBucket: false) is { } clash)
        {
            return new StorageChange<IReadOnlyList<StorageBucketView>>(StorageOutcome.Refused, clash, null);
        }

        // As the page browses: a Cleura link asks its OpenStack project, which sees every container
        // the project has; a CubeFS or MinIO link asks its gateway with the link's own keys.
        return await AttemptAsync<IReadOnlyList<StorageBucketView>>(async () =>
        {
            List<S3BucketInfo> buckets = link.Provider == StorageProvider.CleuraS3
                ? await storage.ListCleuraS3BucketsAsync(tenantId, storageLinkId, ct)
                : await storage.ListS3BucketsAsync(tenantId, storageLinkId, ct);

            return [.. buckets.Select(b => new StorageBucketView(b.Name, b.CreatedAt == default ? null : b.CreatedAt))];
        }, ct);
    }

    public async Task<StorageChange<StorageCorsView>> GetCorsAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange<StorageCorsView>.NotFound;
        }

        if (WhyNotManaged(link, needsBucket: true) is { } clash)
        {
            return new StorageChange<StorageCorsView>(StorageOutcome.Refused, clash, null);
        }

        // A bucket with no CORS configuration answers no rules, not a failure.
        return await AttemptAsync(async () =>
        {
            List<S3CorsRule>? rules = await storage.GetBucketCorsAsync(tenantId, storageLinkId, ct);

            return new StorageCorsView([.. (rules ?? []).Select(r => new StorageCorsRuleView(
                [.. r.AllowedOrigins], [.. r.AllowedMethods], [.. r.AllowedHeaders], r.MaxAgeSeconds))]);
        }, ct);
    }

    public async Task<StorageChange<StoragePolicyView>> GetPolicyAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange<StoragePolicyView>.NotFound;
        }

        if (WhyNotManaged(link, needsBucket: true) is { } clash)
        {
            return new StorageChange<StoragePolicyView>(StorageOutcome.Refused, clash, null);
        }

        return await AttemptAsync(async () => new StoragePolicyView(await storage.GetBucketPolicyAsync(tenantId, storageLinkId, ct)), ct);
    }

    // ── Changing a bucket ──

    public async Task<StorageChange> SetCorsAsync(
        Guid tenantId, Guid storageLinkId, IReadOnlyList<StorageCorsRule>? rules, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange.NotFound;
        }

        // Each rule as the page's form would send it, with the form's defaults for what was left out.
        if (WhyNotCors(rules, out List<S3CorsRule> asked) is { } wrong)
        {
            return new StorageChange(StorageOutcome.Invalid, wrong);
        }

        if (WhyNotManaged(link, needsBucket: true) is { } clash)
        {
            return new StorageChange(StorageOutcome.Refused, clash);
        }

        // All of them at once: the bucket's rules become exactly these, and none removes them all.
        return await AttemptAsync(() => storage.SetBucketCorsAsync(tenantId, storageLinkId, asked, ct), ct);
    }

    public async Task<StorageChange> SetPolicyAsync(Guid tenantId, Guid storageLinkId, string? policy, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange.NotFound;
        }

        // A policy is a JSON object; blank, as on the page, removes it.
        string? asked = string.IsNullOrWhiteSpace(policy) ? null : policy.Trim();

        if (asked is not null && WhyNotAPolicy(asked) is { } wrong)
        {
            return new StorageChange(StorageOutcome.Invalid, wrong);
        }

        if (WhyNotManaged(link, needsBucket: true) is { } clash)
        {
            return new StorageChange(StorageOutcome.Refused, clash);
        }

        return await AttemptAsync(() => storage.SetBucketPolicyAsync(tenantId, storageLinkId, asked, ct), ct);
    }

    public async Task<StorageChange> RotateCredentialsAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange.NotFound;
        }

        // Only a Cleura link's keys are EntKube's to make: it makes new EC2 credentials through the
        // link's OpenStack connection, and checks them against the bucket before it keeps them.
        if (link.Provider != StorageProvider.CleuraS3)
        {
            return new StorageChange(StorageOutcome.Refused,
                $"Only a Cleura S3 link's keys are rotated here, through its OpenStack connection. A {link.Provider} link's keys "
                + "belong to the account they were made in: make new ones there, and register the link again.");
        }

        bool connected = link.OpenStackConnectionId is { } connectionId
            && (await storage.GetOpenStackConnectionsAsync(tenantId, ct)).Any(c => c.Id == connectionId);

        if (!connected)
        {
            return new StorageChange(StorageOutcome.Refused,
                "This Cleura link has no OpenStack connection of the tenant's to make new keys through. Nothing was changed.");
        }

        if (string.IsNullOrWhiteSpace(link.BucketName))
        {
            return new StorageChange(StorageOutcome.Refused,
                "This Cleura link names no bucket to check new keys against, so they are not made. Nothing was changed.");
        }

        // The service keeps the old keys when the new ones could not be made or did not work.
        return await AttemptAsync(() => storage.RotateCleuraS3CredentialsAsync(tenantId, storageLinkId, ct), ct);
    }

    // ── Creating links ──

    public async Task<StorageChange<StorageLinkView>> CreateLinkAsync(Guid tenantId, NewStorageLink request, CancellationToken ct = default)
    {
        if (!await IsTenantsEnvironmentAsync(tenantId, request.EnvironmentId, ct))
        {
            return StorageChange<StorageLinkView>.NotFound;
        }

        // Which cloud: only the two that are just an endpoint and keys. A Cleura or CubeFS bucket is
        // made rather than registered, and MinIO is retired.
        string? wrong = WhyNotAnExternalProvider(request.Provider, out StorageProvider provider);

        string name = (request.Name ?? "").Trim();
        string? endpoint = Blank(request.Endpoint);
        string? bucket = Blank(request.BucketName);
        string? region = Blank(request.Region);
        string? accessKey = Blank(request.AccessKey);
        string? secretKey = Blank(request.SecretKey);
        string? notes = Blank(request.Notes);

        wrong ??= WhyNotAName(name)
            ?? WhyNotAnEndpoint(endpoint)
            ?? (bucket is null ? null : provider == StorageProvider.AzureStorage ? WhyNotAContainer(bucket) : WhyNotABucket(bucket))
            ?? WhyNotARegion(region)
            ?? WhyNotKeys(accessKey, secretKey, required: false)
            ?? WhyNotNotes(notes);

        if (wrong is not null)
        {
            return new StorageChange<StorageLinkView>(StorageOutcome.Invalid, wrong, null);
        }

        // The keys go into the vault, beside the link; the answer is the link.
        return await AttemptAsync(async () =>
        {
            StorageLink made = await storage.CreateStorageLinkAsync(
                tenantId, request.EnvironmentId, provider, name, endpoint, bucket, region, accessKey, secretKey, notes, ct: ct);

            return await ViewOfAsync(tenantId, made, ct);
        }, ct);
    }

    public async Task<StorageChange<StorageLinkView>> CreateCleuraBucketAsync(
        Guid tenantId, NewCleuraBucket request, CancellationToken ct = default)
    {
        // Where it is recorded and what it is made through must both be the tenant's.
        bool connectionIsTheTenants = (await storage.GetOpenStackConnectionsAsync(tenantId, ct))
            .Any(c => c.Id == request.OpenStackConnectionId);

        if (!connectionIsTheTenants || !await IsTenantsEnvironmentAsync(tenantId, request.EnvironmentId, ct))
        {
            return StorageChange<StorageLinkView>.NotFound;
        }

        string bucket = (request.BucketName ?? "").Trim();
        string name = string.IsNullOrWhiteSpace(request.Name) ? bucket : request.Name.Trim();
        string? notes = Blank(request.Notes);

        string? wrong = WhyNotABucket(bucket) ?? WhyNotAName(name) ?? WhyNotNotes(notes);

        if (wrong is not null)
        {
            return new StorageChange<StorageLinkView>(StorageOutcome.Invalid, wrong, null);
        }

        // A bucket already linked through this connection would be a second link to the same
        // bucket, with keys of its own.
        if (await LinkedAlreadyAsync(tenantId, StorageProvider.CleuraS3, l => l.OpenStackConnectionId == request.OpenStackConnectionId, bucket, ct) is { } taken)
        {
            return new StorageChange<StorageLinkView>(StorageOutcome.Refused, taken, null);
        }

        // OpenStack makes the keys and the bucket first; only then is the link recorded, with the
        // keys in the vault. A bucket OpenStack would not make leaves nothing behind.
        return await AttemptAsync(async () =>
        {
            StorageLink made = await storage.ProvisionCleuraS3BucketAsync(
                tenantId, request.EnvironmentId, request.OpenStackConnectionId, bucket, name, notes, ct);

            return await ViewOfAsync(tenantId, made, ct);
        }, ct);
    }

    public async Task<StorageChange<StorageLinkView>> CreateCubeFsBucketAsync(
        Guid tenantId, NewCubeFsBucket request, CancellationToken ct = default)
    {
        // The CubeFS must be an installed one on a cluster of the tenant's, and the environment theirs.
        EntKube.Contracts.Catalog.InstalledComponent? cubefs = (await storage.GetCubeFSComponentsAsync(tenantId, ct))
            .FirstOrDefault(c => c.Id == request.ComponentId);

        if (cubefs is null || !await IsTenantsEnvironmentAsync(tenantId, request.EnvironmentId, ct))
        {
            return StorageChange<StorageLinkView>.NotFound;
        }

        string bucket = (request.BucketName ?? "").Trim();
        string name = string.IsNullOrWhiteSpace(request.Name) ? bucket : request.Name.Trim();
        string? endpoint = Blank(request.Endpoint);
        string? accessKey = Blank(request.AccessKey);
        string? secretKey = Blank(request.SecretKey);
        string? notes = Blank(request.Notes);
        string gatewayNamespace = string.IsNullOrWhiteSpace(cubefs.Namespace) ? DefaultCubeFsNamespace : cubefs.Namespace;

        // The form's fields, all required as on the page. The gateway must be a Service of this
        // CubeFS, inside the cluster: the user's keys are sent to it, and any other URL would have
        // EntKube send them somewhere else.
        string? wrong = WhyNotABucket(bucket)
            ?? WhyNotAGateway(endpoint, gatewayNamespace)
            ?? WhyNotKeys(accessKey, secretKey, required: true)
            ?? WhyNotAName(name)
            ?? WhyNotNotes(notes);

        if (wrong is not null)
        {
            return new StorageChange<StorageLinkView>(StorageOutcome.Invalid, wrong, null);
        }

        if (await LinkedAlreadyAsync(tenantId, StorageProvider.CubeFS, l => l.ComponentId == cubefs.Id, bucket, ct) is { } taken)
        {
            return new StorageChange<StorageLinkView>(StorageOutcome.Refused, taken, null);
        }

        // The gateway is reached through the Kubernetes API server. The service records the link and
        // its keys before it asks for the bucket, so without a way in we stop here, before anything
        // is recorded.
        if (await clusters.ForAsync(tenantId, cubefs.ClusterId, ct) is null)
        {
            return new StorageChange<StorageLinkView>(StorageOutcome.Refused,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {cubefs.ClusterName}, so it cannot reach the CubeFS gateway there. Nothing was recorded.",
                null);
        }

        return await AttemptAsync(async () =>
        {
            StorageLink made = await storage.ProvisionCubeFSBucketAsync(
                tenantId, request.EnvironmentId, cubefs.Id, endpoint!, accessKey!, secretKey!, bucket, name, notes, ct);

            return await ViewOfAsync(tenantId, made, ct);
        }, ct);
    }

    // ── Deleting ──

    public async Task<StorageChange> DeleteLinkAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange.NotFound;
        }

        // Anything still bound to it would keep the link's keys in its Secret with nothing in EntKube
        // left to rotate or remove them.
        if (await UsedByAsync(storageLinkId, ct) is { } usedBy)
        {
            return new StorageChange(StorageOutcome.Refused, usedBy);
        }

        return await AttemptAsync(() => storage.DeleteStorageLinkAsync(tenantId, storageLinkId, ct), ct);
    }

    public async Task<StorageChange> DeleteCleuraBucketAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        StorageLink? link = await FindLinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            return StorageChange.NotFound;
        }

        // Only a bucket EntKube made through OpenStack is EntKube's to delete.
        if (link.Provider != StorageProvider.CleuraS3)
        {
            return new StorageChange(StorageOutcome.Refused,
                $"Only a Cleura S3 bucket is deleted here. A {link.Provider} link is forgotten with DeleteStorageLink, and its bucket stays.");
        }

        if (await UsedByAsync(storageLinkId, ct) is { } usedBy)
        {
            return new StorageChange(StorageOutcome.Refused, usedBy);
        }

        // The objects first, then the bucket, then the link and its keys.
        return await AttemptAsync(() => storage.DeleteCleuraS3BucketAsync(tenantId, storageLinkId, ct), ct);
    }

    // ── Bindings ──

    public async Task<StorageChange<StorageBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewStorageBinding request, CancellationToken ct = default)
    {
        // Both ends must be the tenant's: the deployment the keys go to, and the link they come from.
        if (await FindDeploymentAsync(tenantId, deploymentId, ct) is null
            || await FindLinkAsync(tenantId, request.StorageLinkId, ct) is not { } link)
        {
            return StorageChange<StorageBindingView>.NotFound;
        }

        string secret = string.IsNullOrWhiteSpace(request.SecretName) ? DefaultSecretName : request.SecretName.Trim();

        if (!(secret.Length <= 253 && DnsSubdomain().IsMatch(secret)))
        {
            return new StorageChange<StorageBindingView>(StorageOutcome.Invalid,
                "secretName is a Kubernetes Secret name: lower-case letters, digits, '-' and '.', starting and ending with a letter or digit, at most 253 characters.",
                null);
        }

        // What the deployment already has. Every storage binding writes the same STORAGE_* keys, so
        // two writing one Secret would overwrite each other, and the same link twice is one binding.
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<StorageBinding> existing = await db.StorageBindings.AsNoTracking()
            .Where(b => b.AppDeploymentId == deploymentId)
            .ToListAsync(ct);

        if (existing.FirstOrDefault(b => b.StorageLinkId == link.Id) is { } already)
        {
            return new StorageChange<StorageBindingView>(StorageOutcome.Refused,
                $"{link.Name} is already bound to this deployment, through the Secret '{already.KubernetesSecretName}'. Sync that binding instead.",
                null);
        }

        if (existing.Any(b => b.KubernetesSecretName == secret))
        {
            return new StorageChange<StorageBindingView>(StorageOutcome.Refused,
                $"Another storage binding of this deployment already writes the Secret '{secret}', and their STORAGE_* keys would overwrite each other. Give this one a Secret of its own.",
                null);
        }

        // The binding is recorded and the link's keys are marked for the deployment's namespace; they
        // reach it when the binding is synced.
        return await AttemptAsync(async () =>
        {
            StorageBinding made = await storage.BindStorageToDeploymentAsync(tenantId, link.Id, deploymentId, secret, ct);

            return (await BindingsAsync(tenantId, b => b.Id == made.Id, ct)).Single();
        }, ct);
    }

    public async Task<StorageChange> RemoveBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return StorageChange.NotFound;
        }

        // The service says whether there was a binding to remove; gone between our look and its is
        // answered as not found.
        StorageChange<object> unbound = await AttemptAsync<object>(
            async () => (object)await storage.UnbindStorageAsync(tenantId, bindingId, ct), ct);

        return unbound.Outcome != StorageOutcome.Done
            ? new StorageChange(unbound.Outcome, unbound.Refusal)
            : unbound.Value is true ? StorageChange.Done : StorageChange.NotFound;
    }

    public async Task<StorageChange> SyncBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return StorageChange.NotFound;
        }

        return await AttemptAsync(() => storage.SyncStorageBindingAsync(tenantId, bindingId, ct), ct);
    }

    // ── What every request asks first ──

    private async Task<StorageLink?> FindLinkAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.StorageLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == storageLinkId && l.TenantId == tenantId, ct);
    }

    /// <summary>
    /// A deployment of the tenant's, through its app's customer, on a Kubernetes cluster of the
    /// tenant's: the binding's keys are written into that cluster, so both must be theirs.
    /// </summary>
    private async Task<EntKube.Contracts.Delivery.DeploymentSummary?> FindDeploymentAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct)
    {
        EntKube.Contracts.Delivery.DeploymentSummary? deployment = await delivery.GetDeploymentAsync(tenantId, deploymentId, ct);

        if (deployment is null || await fleet.GetClusterAsync(tenantId, deployment.ClusterId, ct) is null)
        {
            return null;
        }

        return deployment;
    }

    /// <summary>
    /// A binding reached through the deployment it belongs to, of a link of the tenant's; null for
    /// any other, so a row naming a stranger's link is not reached through the tenant's deployment.
    /// </summary>
    private async Task<StorageBinding?> FindBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct)
    {
        if (await FindDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.StorageBindings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.AppDeploymentId == deploymentId
                && b.StorageLink.TenantId == tenantId, ct);
    }

    /// <summary>
    /// The tenant's app bindings that match: each of a link of the tenant's, on a deployment of the
    /// tenant's on a cluster of the tenant's. A row joining one of its links to anyone else's
    /// deployment is left out, and so is one joining its deployment to anyone else's link.
    /// </summary>
    private async Task<IReadOnlyList<StorageBindingView>> BindingsAsync(
        Guid tenantId, System.Linq.Expressions.Expression<Func<StorageBinding, bool>> which, CancellationToken ct)
    {
        Dictionary<Guid, EntKube.Contracts.Delivery.DeploymentSummary> deployments = await DeploymentsAsync(tenantId, ct);

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<StorageBinding> bindings = await db.StorageBindings.AsNoTracking()
            .Include(b => b.StorageLink)
            .Where(b => b.AppDeploymentId != null && b.StorageLink.TenantId == tenantId)
            .Where(which)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);

        return [.. bindings
            .Where(b => deployments.ContainsKey(b.AppDeploymentId!.Value))
            .Select(b => View(b, deployments[b.AppDeploymentId!.Value]))];
    }

    /// <summary>The tenant's deployments, each on a Kubernetes cluster of the tenant's.</summary>
    private async Task<Dictionary<Guid, EntKube.Contracts.Delivery.DeploymentSummary>> DeploymentsAsync(Guid tenantId, CancellationToken ct)
    {
        HashSet<Guid> kubernetes = [.. (await fleet.GetClustersAsync(tenantId, ct)).Select(c => c.Id)];

        return (await delivery.GetDeploymentsForTenantAsync(tenantId, ct))
            .Where(d => kubernetes.Contains(d.ClusterId))
            .ToDictionary(d => d.Id);
    }

    private async Task<bool> IsTenantsEnvironmentAsync(Guid tenantId, Guid environmentId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Environments.AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);
    }

    /// <summary>
    /// What is still bound to a link, said as a refusal; null when nothing is. Every row counts,
    /// whoever's deployment or component it names: each would be left holding the link's keys.
    /// </summary>
    private async Task<string?> UsedByAsync(Guid storageLinkId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        int apps = await db.StorageBindings.CountAsync(b => b.StorageLinkId == storageLinkId && b.AppDeploymentId != null, ct);
        int components = await db.StorageBindings.CountAsync(b => b.StorageLinkId == storageLinkId && b.ComponentId != null, ct);

        if (apps + components == 0)
        {
            return null;
        }

        return $"Used by {apps} app binding(s) and {components} component binding(s). Unbind them first: they would keep "
            + "the link's keys in their Secrets with nothing in EntKube left to rotate or remove them.";
    }

    /// <summary>The tenant's link of that provider to that bucket, said as a refusal; null when there is none.</summary>
    private async Task<string?> LinkedAlreadyAsync(
        Guid tenantId, StorageProvider provider, System.Linq.Expressions.Expression<Func<StorageLink, bool>> through,
        string bucket, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        StorageLink? linked = await db.StorageLinks.AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.Provider == provider && l.BucketName == bucket)
            .Where(through)
            .FirstOrDefaultAsync(ct);

        return linked is null
            ? null
            : $"The bucket '{bucket}' is already linked, as '{linked.Name}'. Bind that link, or choose another bucket name.";
    }

    private static async Task<Dictionary<Guid, string>> EnvironmentNamesAsync(DataServicesDbContext db, Guid tenantId, CancellationToken ct)
        => await db.Environments.Where(e => e.TenantId == tenantId).ToDictionaryAsync(e => e.Id, e => e.Name, ct);

    private static async Task<Dictionary<Guid, int>> BindingCountsAsync(DataServicesDbContext db, Guid tenantId, CancellationToken ct)
        => await db.StorageBindings.AsNoTracking()
            .Where(b => b.StorageLink.TenantId == tenantId)
            .GroupBy(b => b.StorageLinkId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

    private async Task<StorageLinkView> ViewOfAsync(Guid tenantId, StorageLink link, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return View(link, await EnvironmentNamesAsync(db, tenantId, ct), await BindingCountsAsync(db, tenantId, ct));
    }

    // ── What the service, the object store and OpenStack say ──

    /// <summary>
    /// The service's answer, or its refusal. By the time it is called every check of ours has passed,
    /// so what it, the object store, OpenStack or Kubernetes refused is the caller's to read: the
    /// service says no with <see cref="InvalidOperationException"/>, and the S3 client and the HTTP
    /// underneath it with their own.
    /// </summary>
    private static async Task<StorageChange<T>> AttemptAsync<T>(Func<Task<T>> act, CancellationToken ct) where T : class
    {
        try
        {
            return new StorageChange<T>(StorageOutcome.Done, null, await act());
        }
        catch (Exception refused) when (IsARefusal(refused, ct))
        {
            return new StorageChange<T>(OutcomeOf(refused), refused.Message, null);
        }
    }

    private static async Task<StorageChange> AttemptAsync(Func<Task> act, CancellationToken ct)
    {
        try
        {
            await act();
            return StorageChange.Done;
        }
        catch (Exception refused) when (IsARefusal(refused, ct))
        {
            return new StorageChange(OutcomeOf(refused), refused.Message);
        }
    }

    /// <summary>
    /// What counts as being told no, rather than as a fault of EntKube's own: the service's refusals,
    /// and an object store, OpenStack or Kubernetes that answered with an error, did not answer, or
    /// took too long. A cancellation the caller asked for is not one of them.
    /// </summary>
    private static bool IsARefusal(Exception refused, CancellationToken ct) => refused switch
    {
        InvalidOperationException => true,
        Amazon.Runtime.AmazonServiceException => true,
        Amazon.Runtime.AmazonClientException => true,
        HttpRequestException => true,
        k8s.Autorest.HttpOperationException => true,
        OperationCanceledException => !ct.IsCancellationRequested,
        _ => false,
    };

    /// <summary>
    /// How a refusal is answered. The service's own "in use" refusal is a clash, as ours is: a link
    /// something is still bound to. Everything else got past every check here and was refused
    /// further on.
    /// </summary>
    private static StorageOutcome OutcomeOf(Exception refused)
        => refused is InvalidOperationException && refused.Message.StartsWith("Used by", StringComparison.Ordinal)
            ? StorageOutcome.Refused
            : StorageOutcome.Failed;

    // ── Names, URLs, keys, CORS and policies ──

    /// <summary>
    /// Why EntKube cannot answer for a link's bucket; null when it can. It manages the buckets of
    /// Cleura, CubeFS and MinIO links; an AWS or Azure account's are managed in that cloud.
    /// </summary>
    private static string? WhyNotManaged(StorageLink link, bool needsBucket)
    {
        if (link.Provider is not (StorageProvider.CleuraS3 or StorageProvider.CubeFS or StorageProvider.MinIO))
        {
            return $"EntKube does not manage the buckets of a {link.Provider} link: their CORS rules and policies are kept in "
                + "that cloud's own console. It manages Cleura S3, CubeFS and MinIO buckets.";
        }

        if (needsBucket && (string.IsNullOrWhiteSpace(link.BucketName) || string.IsNullOrWhiteSpace(link.Endpoint)))
        {
            return "This link names no bucket, or no endpoint to reach it at, so there is no bucket to ask.";
        }

        return null;
    }

    private static string? WhyNotAnExternalProvider(string? asked, out StorageProvider provider)
    {
        provider = StorageProvider.AwsS3;

        switch (asked)
        {
            case nameof(StorageProvider.AwsS3):
                provider = StorageProvider.AwsS3;
                return null;

            case nameof(StorageProvider.AzureStorage):
                provider = StorageProvider.AzureStorage;
                return null;

            case nameof(StorageProvider.CleuraS3):
                return "provider CleuraS3 is made, not registered: POST /storage-links/cleura-buckets (CreateCleuraBucket) makes the bucket and its keys.";

            case nameof(StorageProvider.CubeFS):
                return "provider CubeFS is made, not registered: POST /storage-links/cubefs-buckets (CreateCubeFsBucket) makes the bucket on the CubeFS gateway.";

            case nameof(StorageProvider.MinIO):
                return "provider MinIO is retired; a MinIO tenant is not registered through the API.";

            default:
                return "provider is AwsS3 or AzureStorage.";
        }
    }

    private static string? WhyNotAName(string name)
        => name.Length is > 0 and <= MaxNameLength && !name.Any(char.IsControl)
            ? null
            : $"name is required: one line, at most {MaxNameLength} characters.";

    private static string? WhyNotNotes(string? notes)
        => notes is null || (notes.Length <= MaxNotesLength && !notes.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t')))
            ? null
            : $"notes is at most {MaxNotesLength} characters of text.";

    /// <summary>An endpoint is an http(s) URL of its own and nothing else.</summary>
    private static string? WhyNotAnEndpoint(string? endpoint)
    {
        if (endpoint is null)
        {
            return null;
        }

        bool url = endpoint.Length <= 2048
            && !endpoint.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))
            && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            && uri.Scheme is "http" or "https"
            && string.IsNullOrEmpty(uri.UserInfo);

        return url ? null : "endpoint is the bucket's S3 or Blob endpoint, an http(s) URL such as https://s3.eu-north-1.amazonaws.com.";
    }

    /// <summary>
    /// The CubeFS gateway: a Service inside the cluster, in the CubeFS's own namespace, reached
    /// through the Kubernetes API server. Required, as on the page.
    /// </summary>
    private static string? WhyNotAGateway(string? endpoint, string gatewayNamespace)
    {
        string why = $"endpoint is required: the CubeFS object gateway's Service in the cluster, in the namespace {gatewayNamespace}, "
            + $"such as http://objectnode.{gatewayNamespace}.svc.cluster.local:17410.";

        if (endpoint is null || WhyNotAnEndpoint(endpoint) is not null)
        {
            return why;
        }

        (string Service, string Namespace, int Port)? service = KubernetesS3Proxy.ParseInternalServiceUrl(endpoint);

        return service is { } s && s.Namespace == gatewayNamespace && ServiceLabel().IsMatch(s.Service) ? null : why;
    }

    /// <summary>
    /// A bucket name as S3 takes it: 3 to 63 lower-case letters, digits, '.' and '-', starting and
    /// ending with a letter or digit, no two dots together, and not shaped like an IP address.
    /// </summary>
    private static string? WhyNotABucket(string bucket)
    {
        bool fits = S3Bucket().IsMatch(bucket)
            && !bucket.Contains("..", StringComparison.Ordinal)
            && !bucket.Contains(".-", StringComparison.Ordinal)
            && !bucket.Contains("-.", StringComparison.Ordinal)
            && !IpShaped().IsMatch(bucket)
            && !bucket.StartsWith("xn--", StringComparison.Ordinal)
            && !bucket.EndsWith("-s3alias", StringComparison.Ordinal);

        return fits
            ? null
            : "bucketName is 3 to 63 lower-case letters, digits, '.' and '-', starting and ending with a letter or digit, "
                + "with no two dots together and not shaped like an IP address.";
    }

    /// <summary>An Azure container's name: 3 to 63 lower-case letters, digits and single hyphens.</summary>
    private static string? WhyNotAContainer(string container)
        => AzureContainer().IsMatch(container) && !container.Contains("--", StringComparison.Ordinal)
            ? null
            : "bucketName is the Azure container: 3 to 63 lower-case letters, digits and single '-', starting and ending with a letter or digit.";

    private static string? WhyNotARegion(string? region)
        => region is null || Region().IsMatch(region)
            ? null
            : "region is a region's name, such as eu-north-1 or swedencentral: letters, digits and '-'.";

    /// <summary>The keys go together; each is one word of printable characters.</summary>
    private static string? WhyNotKeys(string? accessKey, string? secretKey, bool required)
    {
        if ((accessKey is null) != (secretKey is null) || (required && accessKey is null))
        {
            return required
                ? "accessKey and secretKey are required: the CubeFS user's keys the bucket is made with."
                : "accessKey and secretKey go together: send both, or neither.";
        }

        bool fits = new[] { accessKey, secretKey }.All(k => k is null
            || (k.Length <= MaxKeyLength && !k.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))));

        return fits ? null : $"accessKey and secretKey are each one word of printable characters, at most {MaxKeyLength}.";
    }

    /// <summary>A bucket policy is a JSON object, at most S3's 20 KB.</summary>
    private static string? WhyNotAPolicy(string policy)
    {
        string why = "policy is a bucket policy: a JSON object such as {\"Version\":\"2012-10-17\",\"Statement\":[...]}, "
            + "at most 20 KB. Send null to remove it.";

        if (policy.Length > MaxPolicyLength)
        {
            return why;
        }

        try
        {
            using JsonDocument parsed = JsonDocument.Parse(policy);
            return parsed.RootElement.ValueKind == JsonValueKind.Object ? null : why;
        }
        catch (JsonException)
        {
            return why;
        }
    }

    /// <summary>
    /// Why rules as asked for are not ones the page's form would send; null when they are, with them
    /// as the service takes them. What a rule leaves out is the form's default: the methods GET, PUT,
    /// POST and DELETE, every header, and an hour.
    /// </summary>
    private static string? WhyNotCors(IReadOnlyList<StorageCorsRule>? rules, out List<S3CorsRule> asked)
    {
        asked = [];

        if (rules is null)
        {
            return "rules is required: the bucket's CORS rules, all of them. An empty list removes every rule.";
        }

        if (rules.Count > MaxCorsRules)
        {
            return $"rules is at most {MaxCorsRules} rules.";
        }

        for (int i = 0; i < rules.Count; i++)
        {
            StorageCorsRule rule = rules[i];
            string at = $"rules[{i}]";

            List<string> origins = [.. (rule.AllowedOrigins ?? []).Select(o => (o ?? "").Trim())];

            if (origins.Count is 0 or > MaxCorsOrigins)
            {
                return $"{at}.allowedOrigins is required: 1 to {MaxCorsOrigins} web origins the bucket may be called from.";
            }

            if (origins.FindIndex(o => !(o == "*" || (o.Length <= 255 && WebOrigin().IsMatch(o)))) is int badOrigin and >= 0)
            {
                return $"{at}.allowedOrigins[{badOrigin}] is not a web origin. Use * or scheme://host[:port], such as "
                    + "https://shop.example.com or https://*.example.com, with no path.";
            }

            List<string> methods = rule.AllowedMethods is null
                ? [.. DefaultCorsMethods]
                : [.. rule.AllowedMethods.Select(m => (m ?? "").Trim().ToUpperInvariant())];

            if (methods.Count == 0 || methods.Any(m => !CorsMethods.Contains(m)))
            {
                return $"{at}.allowedMethods is one or more of GET, PUT, POST, DELETE and HEAD; S3 takes no other for CORS.";
            }

            List<string> headers = rule.AllowedHeaders is null
                ? [.. DefaultCorsHeaders]
                : [.. rule.AllowedHeaders.Select(h => (h ?? "").Trim())];

            if (headers.Any(h => !HeaderName().IsMatch(h)))
            {
                return $"{at}.allowedHeaders are header names, such as Content-Type or x-amz-*, or * for any.";
            }

            int maxAge = rule.MaxAgeSeconds ?? DefaultCorsAgeSeconds;

            if (maxAge is < 0 or > MaxCorsAgeSeconds)
            {
                return $"{at}.maxAgeSeconds is 0 to {MaxCorsAgeSeconds}: how long a browser may remember the answer.";
            }

            asked.Add(new S3CorsRule
            {
                AllowedOrigins = origins,
                AllowedMethods = [.. methods.Distinct()],
                AllowedHeaders = headers,
                MaxAgeSeconds = maxAge,
            });
        }

        return null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex ServiceLabel();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex DnsSubdomain();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex S3Bucket();

    [GeneratedRegex(@"^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}$")]
    private static partial Regex IpShaped();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$")]
    private static partial Regex AzureContainer();

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex Region();

    [GeneratedRegex(@"^https?://(\*\.)?[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*(:[0-9]{1,5})?$")]
    private static partial Regex WebOrigin();

    [GeneratedRegex(@"^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,128}$")]
    private static partial Regex HeaderName();

    private static StorageLinkView View(StorageLink l, Dictionary<Guid, string> environments, Dictionary<Guid, int> bindings)
        => new(l.Id, l.Name, l.Provider.ToString(), l.EnvironmentId, environments.GetValueOrDefault(l.EnvironmentId, ""),
            l.Endpoint, l.BucketName, l.Region, l.ComponentId, l.OpenStackConnectionId, l.Notes,
            bindings.GetValueOrDefault(l.Id), l.CreatedAt);

    /// <summary>A binding as the app's page shows it: the link, the deployment and the Secret. Never a key.</summary>
    private static StorageBindingView View(StorageBinding b, EntKube.Contracts.Delivery.DeploymentSummary d)
        => new(b.Id, b.StorageLinkId, b.StorageLink.Name, b.StorageLink.Provider.ToString(),
            d.Id, d.Name, d.AppId, d.AppName, d.Namespace ?? "",
            b.KubernetesSecretName, b.SyncEnabled, b.LastSyncedAt, b.CreatedAt);
}
