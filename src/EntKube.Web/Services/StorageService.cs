using System.Text;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.Agents;
using k8s;
using k8s.Models;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Asks a CubeFS object gateway to make the bucket a storage link names, using the given keys and
/// reaching the gateway through the cluster of the link's component.
/// </summary>
public delegate Task CubeFsBucketMaker(
    StorageLink link, string accessKey, string secretKey, CancellationToken ct);

/// <summary>
/// A MinIO bucket discovered from a cluster's MinIO tenant/instance.
/// </summary>
public class MinioBucketInfo
{
    public required string Name { get; set; }
    public required string ClusterName { get; set; }
    public required string EnvironmentName { get; set; }
    public required string Namespace { get; set; }
    public string? Endpoint { get; set; }
    public string? Storage { get; set; }
    public string? Status { get; set; }
    /// <summary>"green", "yellow", or "red" from .status.healthStatus. Null on older operator versions.</summary>
    public string? HealthStatus { get; set; }
    public DateTime? CreatedAt { get; set; }
    public Guid ClusterId { get; set; }
    public List<PodInfo> Pods { get; set; } = [];
}

/// <summary>
/// Manages storage discovery and links for a tenant:
/// - Discovers MinIO tenants/buckets from clusters with the MinIO operator installed
/// - CRUD for external storage links (AWS S3, Azure Storage, Cleura S3)
/// - Credentials for external storage are kept in the vault
///
/// MinIO discovery reads the MinIO Tenant CRD from clusters.
/// External providers are registered manually — the service stores metadata
/// in StorageLink entities and credentials in the VaultSecret table.
/// </summary>
public class StorageService(IDbContextFactory<ApplicationDbContext> dbFactory, VaultService vaultService, OpenStackS3Service openStackS3, OpenStackKeystoneClient keystone, ClusterEgressRelay egressRelay, ClusterEgressTunnel egressTunnel, AgentRegistry agentRegistry, IKubernetesClientFactory k8sFactory, EntKube.Web.Services.Clusters.IClusterClientFactory clusterClients, EntKube.Contracts.Catalog.ICatalogApi catalog, StorageLinkClientFactory storageClientFactory, IConfiguration? configuration = null,
    // Optional, and last, so the existing positional constructions keep compiling. Safe to be
    // absent: BeginOperation only ever suppresses the second and later questions of one action,
    // never a refusal — so a null gate means more dialogs, never fewer.
    EntKube.Web.Services.ClusterChanges.IClusterChangeGate? gate = null,
    // The one call that reaches a CubeFS gateway, so the decisions around it (what is recorded,
    // and when) can be tested without a cluster. Left null, the real gateway call is used.
    CubeFsBucketMaker? makeCubeFsBucket = null)
{
    // CubeFS service coordinates for in-cluster access, overridable per deployment via config
    // (the CubeFS Helm chart's service names/ports can differ). Defaults match the chart's
    // conventional master (client port 17010) and object-gateway (17410) services.
    private string CubeFsMasterService => configuration?["CubeFS:MasterService"] ?? "master";
    private int CubeFsMasterPort => int.TryParse(configuration?["CubeFS:MasterPort"], out int p) ? p : 17010;
    private string CubeFsObjectNodeService => configuration?["CubeFS:ObjectNodeService"] ?? "objectnode";
    private int CubeFsObjectNodePort => int.TryParse(configuration?["CubeFS:ObjectNodePort"], out int p) ? p : 17410;

    // ──────── Operator Status ────────

    /// <summary>
    /// Checks if MinIO is installed on any of the tenant's clusters.
    /// </summary>
    public async Task<bool> IsMinioAvailableAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Two catalog keys mean two names, and the contract's find-by-key takes one — so the
        // predicate stays here, in memory, over the tenant's own components. Which is the shape
        // the other seven "is this operator installed" callers already use.
        return (await catalog.GetComponentsForTenantAsync(tenantId, ct))
            .Any(c => (c.Name == "minio" || c.Name == "minio-operator")
                && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);
    }

    /// <summary>
    /// Lists installed CubeFS components across the tenant's clusters, so the UI can offer
    /// them as the target for provisioning an S3 bucket on the CubeFS object gateway.
    /// </summary>
    public async Task<List<EntKube.Contracts.Catalog.InstalledComponent>> GetCubeFSComponentsAsync(Guid tenantId, CancellationToken ct = default)
        =>
        [
            .. (await catalog.FindComponentsAsync(tenantId, "cubefs", ct))
                .Where(c => c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed)
                .OrderBy(c => c.ClusterName, StringComparer.OrdinalIgnoreCase),
        ];

    // ──────── MinIO Discovery ────────

    /// <summary>
    /// Discovers MinIO instances running on the tenant's clusters by querying
    /// for MinIO Tenant CRDs or by checking the MinIO service endpoints.
    /// Returns basic info about each MinIO deployment found.
    /// </summary>
    public async Task<List<MinioBucketInfo>> GetMinioInstancesAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Find clusters with MinIO installed.

        // Which clusters run MinIO is Catalog's answer, not an EXISTS into its table. The two
        // names are the operator's and the chart's, so that half stays in memory.
        HashSet<Guid> minioClusterIds =
        [
            .. (await catalog.GetComponentsForTenantAsync(tenantId, ct))
                .Where(c => (c.Name == "minio" || c.Name == "minio-operator")
                    && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed)
                .Select(c => c.ClusterId),
        ];

        List<KubernetesCluster> clusters = minioClusterIds.Count == 0
            ? []
            : await db.KubernetesClusters
                .Include(k => k.Environment)
                .Where(k => k.TenantId == tenantId && minioClusterIds.Contains(k.Id))
                .ToListAsync(ct);

        List<MinioBucketInfo> results = [];

        foreach (KubernetesCluster cluster in clusters)
        {
            // The seam resolves the credential, so the "has no kubeconfig" check is now the same
            // null it already returns for "not this tenant's".
            EntKube.Web.Services.Clusters.IClusterClient? clusterAccess =
                await clusterClients.ForAsync(tenantId, cluster.Id, ct);

            if (clusterAccess is null)
            {
                continue;
            }

            try
            {
                List<MinioBucketInfo> instances = await QueryMinioTenantsAsync(clusterAccess, cluster, ct);
                results.AddRange(instances);
            }
            catch
            {
                // Cluster unreachable — skip gracefully.
            }
        }

        return results;
    }

    /// <summary>
    /// Queries a cluster for MinIO Tenant CRDs (minio.min.io/v2).
    /// </summary>
    private static async Task<List<MinioBucketInfo>> QueryMinioTenantsAsync(
        EntKube.Web.Services.Clusters.IClusterClient clusterAccess, KubernetesCluster cluster,
        CancellationToken ct)
    {
        // The cluster row is still passed, for the environment and display names this builds its
        // results from. What it no longer carries out of here is the credential.
        using Kubernetes client = clusterAccess.CreateSdkClient();

        object response = await client.CustomObjects.ListClusterCustomObjectAsync(
            group: "minio.min.io",
            version: "v2",
            plural: "tenants",
            cancellationToken: ct);

        JsonElement json = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(response));

        List<MinioBucketInfo> results = [];

        if (json.TryGetProperty("items", out JsonElement items))
        {
            foreach (JsonElement item in items.EnumerateArray())
            {
                MinioBucketInfo info = ParseMinioTenant(item, cluster);

                try
                {
                    V1PodList podList = await client.CoreV1.ListNamespacedPodAsync(
                        info.Namespace,
                        labelSelector: $"v1.min.io/tenant={info.Name}",
                        cancellationToken: ct);

                    info.Pods = podList.Items.Select(pod => new PodInfo
                    {
                        Name = pod.Metadata.Name,
                        Namespace = info.Namespace,
                        Status = pod.Status?.Phase ?? "Unknown",
                        ReadyContainers = pod.Status?.ContainerStatuses?.Count(cs => cs.Ready) ?? 0,
                        TotalContainers = pod.Spec?.Containers?.Count ?? 0,
                        Restarts = pod.Status?.ContainerStatuses?.Sum(cs => cs.RestartCount) ?? 0,
                        StartTime = pod.Status?.StartTime,
                        Containers = (pod.Status?.ContainerStatuses ?? []).Select(cs => new ContainerInfo
                        {
                            Name = cs.Name,
                            Image = cs.Image ?? "",
                            Ready = cs.Ready,
                            RestartCount = cs.RestartCount,
                            State = cs.State?.Running is not null ? "Running"
                                : cs.State?.Waiting is not null ? $"Waiting: {cs.State.Waiting.Reason}"
                                : cs.State?.Terminated is not null ? $"Terminated: {cs.State.Terminated.Reason}"
                                : "Unknown"
                        }).ToList()
                    }).ToList();
                }
                catch
                {
                    // Pod listing failed — leave Pods empty, status badge is still shown.
                }

                results.Add(info);
            }
        }

        return results;
    }

    private static MinioBucketInfo ParseMinioTenant(JsonElement item, KubernetesCluster cluster)
    {
        JsonElement metadata = item.GetProperty("metadata");

        string name = metadata.GetProperty("name").GetString() ?? "unknown";
        string ns = metadata.GetProperty("namespace").GetString() ?? "default";

        // Try to get storage and status from the spec/status.

        string? storage = null;

        if (item.TryGetProperty("spec", out JsonElement spec)
            && spec.TryGetProperty("pools", out JsonElement pools))
        {
            foreach (JsonElement pool in pools.EnumerateArray())
            {
                if (pool.TryGetProperty("volumeClaimTemplate", out JsonElement vct)
                    && vct.TryGetProperty("spec", out JsonElement vctSpec)
                    && vctSpec.TryGetProperty("resources", out JsonElement res)
                    && res.TryGetProperty("requests", out JsonElement req)
                    && req.TryGetProperty("storage", out JsonElement storEl))
                {
                    storage = storEl.GetString();
                    break;
                }
            }
        }

        string status = "Unknown";
        string? healthStatus = null;

        if (item.TryGetProperty("status", out JsonElement statusEl))
        {
            if (statusEl.TryGetProperty("currentState", out JsonElement stateEl))
                status = stateEl.GetString() ?? "Unknown";

            if (statusEl.TryGetProperty("healthStatus", out JsonElement healthEl))
                healthStatus = healthEl.GetString();
        }

        DateTime? createdAt = metadata.TryGetProperty("creationTimestamp", out JsonElement tsEl)
            ? tsEl.GetDateTime() : null;

        // The MinIO operator creates a service named after the tenant CR (e.g. "my-tenant.my-ns.svc...").
        // Standalone MinIO also uses the release name. Either way, the service name matches the CR/release name.
        //
        // TLS detection: MinIO operator enables TLS by default (requestAutoCert: true).
        // Only use http:// if requestAutoCert is explicitly false AND no external cert secret is configured.
        bool tlsEnabled = true;
        if (item.TryGetProperty("spec", out JsonElement tlsSpec))
        {
            if (tlsSpec.TryGetProperty("requestAutoCert", out JsonElement autocertEl)
                && autocertEl.ValueKind == JsonValueKind.False)
            {
                // requestAutoCert disabled — only plain HTTP if no external cert is set either.
                bool hasExternalCert = tlsSpec.TryGetProperty("externalCertSecret", out JsonElement extCert)
                    && extCert.ValueKind != JsonValueKind.Null
                    && extCert.ValueKind != JsonValueKind.Undefined;
                tlsEnabled = hasExternalCert;
            }
        }

        string scheme = tlsEnabled ? "https" : "http";
        string endpoint = $"{scheme}://{name}.{ns}.svc.cluster.local:9000";

        return new MinioBucketInfo
        {
            Name = name,
            ClusterName = cluster.Name,
            EnvironmentName = cluster.Environment.Name,
            Namespace = ns,
            Endpoint = endpoint,
            Storage = storage,
            Status = status,
            HealthStatus = healthStatus,
            CreatedAt = createdAt,
            ClusterId = cluster.Id
        };
    }

    // ──────── Storage Links (External Providers) ────────

    /// <summary>
    /// Lists all storage links for a tenant, optionally filtered by environment.
    /// </summary>
    public async Task<List<StorageLink>> GetStorageLinksAsync(
        Guid tenantId, Guid? environmentId = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Component is NOT included: its one reader was StorageTab's "is this MinIO instance
        // already registered?" check, which wanted the component's cluster id. The page asks
        // ICatalogApi for that now, so this stops loading Catalog's rows through Secrets' own.
        IQueryable<StorageLink> query = db.StorageLinks
            .Include(s => s.Environment)
            .Where(s => s.TenantId == tenantId);

        if (environmentId.HasValue)
        {
            query = query.Where(s => s.EnvironmentId == environmentId.Value);
        }

        return await query.OrderBy(s => s.Provider).ThenBy(s => s.Name).ToListAsync(ct);
    }

    /// <summary>
    /// Creates a new external storage link and stores its credentials in the vault.
    /// The access key and secret key are encrypted and kept as component-free vault secrets.
    /// For Cleura S3, an OpenStack connection ID is required.
    /// </summary>
    public async Task<StorageLink> CreateStorageLinkAsync(
        Guid tenantId,
        Guid environmentId,
        StorageProvider provider,
        string name,
        string? endpoint,
        string? bucketName,
        string? region,
        string? accessKey,
        string? secretKey,
        string? notes,
        Guid? openStackConnectionId = null,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // The ids handed to us decide where this bucket lives and how it is reached later: the
        // environment it is filed under, and for Cleura the OpenStack project whose password and
        // egress route every bucket call will use. Both must be this tenant's own, and that is
        // checked before anything is written — a link carrying a stranger's connection would
        // later send our traffic out through their proxy.
        await EnsureOwnEnvironmentAsync(db, tenantId, environmentId, ct);

        if (openStackConnectionId.HasValue)
        {
            await EnsureOwnOpenStackConnectionAsync(db, tenantId, openStackConnectionId.Value, ct);
        }

        StorageLink link = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EnvironmentId = environmentId,
            Provider = provider,
            Name = name,
            Endpoint = endpoint,
            BucketName = bucketName,
            Region = region,
            Notes = notes,
            OpenStackConnectionId = openStackConnectionId
        };

        db.StorageLinks.Add(link);
        await db.SaveChangesAsync(ct);

        // Store credentials in the vault scoped to this storage link.

        if (!string.IsNullOrWhiteSpace(accessKey))
        {
            await vaultService.InitializeVaultAsync(tenantId, ct);
            await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "ACCESS_KEY", accessKey, ct);
        }

        if (!string.IsNullOrWhiteSpace(secretKey))
        {
            await vaultService.InitializeVaultAsync(tenantId, ct);
            await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "SECRET_KEY", secretKey, ct);
        }

        return link;
    }

    /// <summary>
    /// Registers a discovered MinIO Tenant as a StorageLink so it can be browsed
    /// and managed like any other storage provider. Credentials are stored in the vault.
    /// ComponentId is set to the minio/minio-operator component on the cluster so the
    /// link is scoped to a specific cluster, preventing false "already registered" matches
    /// when multiple clusters share the same tenant namespace name.
    /// </summary>
    public async Task<StorageLink> RegisterMinioTenantAsync(
        Guid tenantId,
        Guid environmentId,
        Guid clusterId,
        string name,
        string endpoint,
        string accessKey,
        string secretKey,
        string? notes,
        CancellationToken ct = default)
    {
        StorageLink link = await CreateStorageLinkAsync(
            tenantId,
            environmentId,
            StorageProvider.MinIO,
            name,
            endpoint,
            bucketName: null,
            region: "us-east-1",
            accessKey,
            secretKey,
            notes,
            ct: ct);

        // Attach the link to the minio operator/standalone component on this cluster so that
        // IsMinioRegistered can distinguish tenants on different clusters by cluster identity.
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Was `c.ClusterId == clusterId` with no tenant predicate, so any cluster's MinIO
        // component could be attached to this tenant's link. The contract resolves the cluster
        // tenant-first; the two-name predicate stays in memory as above.
        EntKube.Contracts.Catalog.InstalledComponent? component = (await catalog.GetComponentsForClusterAsync(tenantId, clusterId, ct))
            .FirstOrDefault(c => c.Name is "minio-operator" or "minio");

        if (component is not null)
        {
            StorageLink? stored = await db.StorageLinks.FindAsync([link.Id], ct);
            if (stored is not null)
            {
                stored.ComponentId = component.Id;
                await db.SaveChangesAsync(ct);
            }
        }

        return link;
    }

    /// <summary>
    /// Updates an existing storage link's metadata. Credentials are updated
    /// separately via the vault.
    /// </summary>
    /// <param name="tenantId">
    /// Whose link. Its sibling <see cref="DeleteStorageLinkAsync"/> took a tenant and this did
    /// not, which is the giveaway: the endpoint and bucket name are editable here, so an
    /// unscoped update repoints where a stranger's data is written.
    /// </param>
    public async Task UpdateStorageLinkAsync(
        Guid tenantId,
        Guid linkId,
        string name,
        string? endpoint,
        string? bucketName,
        string? region,
        string? notes,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // ⚠️ This one deletes, and nothing downstream could have refused it: a storage link is
        // just a row, so there is no cluster seam between a bare id and the row being gone. The
        // link names the bucket and carries the vaulted credentials for it.
        StorageLink? link = await db.StorageLinks
            .FirstOrDefaultAsync(l => l.Id == linkId && l.TenantId == tenantId, ct);

        if (link is null)
        {
            return;
        }

        link.Name = name;
        link.Endpoint = endpoint;
        link.BucketName = bucketName;
        link.Region = region;
        link.Notes = notes;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Deletes a storage link and its associated vault secrets — but only once nothing uses it.
    /// While anything still does, the delete is refused before anything changes, and the refusal
    /// names every user so the operator knows what to move first.
    /// </summary>
    public async Task DeleteStorageLinkAsync(Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // ⚠️ This one deletes, and nothing downstream could have refused it: a storage link is
        // just a row, so there is no cluster seam between a bare id and the row being gone. The
        // link names the bucket and carries the vaulted credentials for it.
        StorageLink? link = await db.StorageLinks
            .FirstOrDefaultAsync(l => l.Id == linkId && l.TenantId == tenantId, ct);

        if (link is null)
        {
            return;
        }

        // Before anything goes, we ask who still leans on this bucket. The database's delete
        // rules would otherwise answer for us, quietly: bindings and dump records vanish with the
        // link, and every cluster, realm and registry pointing at it is left pointing at nothing.
        await RefuseWhileStorageLinkInUseAsync(db, tenantId, link, ct);

        // Remove vault secrets associated with this link.

        List<VaultSecret> secrets = await vaultService.GetStorageLinkSecretsAsync(tenantId, linkId, ct);

        foreach (VaultSecret secret in secrets)
        {
            await vaultService.DeleteSecretAsync(tenantId, secret.Id, ct);
        }

        db.StorageLinks.Remove(link);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Refuses, in plain words, while anything of this tenant's still uses the link. Returns
    /// quietly when nothing does, so the caller can go on and delete.
    /// </summary>
    private async Task RefuseWhileStorageLinkInUseAsync(
        ApplicationDbContext db, Guid tenantId, StorageLink link, CancellationToken ct)
    {
        List<string> uses = await DescribeStorageLinkUsesAsync(db, tenantId, link.Id, ct);

        if (uses.Count == 0)
        {
            return;
        }

        // One refusal that lists everything, so the operator does not move one thing, try again
        // and only then learn about the next. The Storage tab shows this message as it is; its own
        // type lets the API answer it as a clash rather than as a failure worth trying again.
        throw new StorageLinkInUseException(
            $"The storage link '{link.Name}' is still in use, so nothing was deleted. "
            + $"Used by: {string.Join("; ", uses)}. "
            + "Point these at another storage link, or remove them, and try again.");
    }

    /// <summary>
    /// Everything of this tenant's that still leans on a storage link, in the words an operator
    /// would use to go and find it. Empty means the link can go.
    ///
    /// <para><b>What counts as a use, and why.</b> Something counts when deleting the link would
    /// break it, or strand data in the bucket, without anyone being told:</para>
    /// <list type="bullet">
    ///   <item>A storage binding — the link's keys are synced into that workload's namespace, and
    ///   the binding is cascade-deleted with the link, so the workload silently loses its storage.</item>
    ///   <item>A Postgres, MongoDB or RabbitMQ cluster, or a Keycloak realm, that backs up to it —
    ///   the database sets their link to null, so their backups stop having anywhere to go.</item>
    ///   <item>Backups, dumps and snapshots already kept in it (RabbitMQ, Keycloak, Postgres dumps,
    ///   etcd) — those records are what a restore reads; without the link they point at a bucket
    ///   EntKube can no longer reach, and the dump records are cascade-deleted outright.</item>
    ///   <item>Harbor's image storage, an Elasticsearch or bare-metal cluster's snapshot target,
    ///   the mail server's message store, the tenant's telemetry storage and its support
    ///   attachment storage — all of them write there, and none would be told it had gone.</item>
    ///   <item>Stored ticket attachments — the files a customer sent live in that bucket.</item>
    ///   <item>A component whose own configuration names the link — Loki, Mimir, Tempo and Velero
    ///   keep it there rather than in a table of their own.</item>
    /// </list>
    /// <para><b>What does not count.</b> An app's storage <em>allowance</em> says the app may use
    /// the bucket; it is a permission, not a use, and it goes with the link. The link's own vault
    /// keys are part of the link and are deleted with it.</para>
    ///
    /// <para>Every lookup is this tenant's own. A stranger's row carrying this link's id is
    /// neither counted nor named: naming it would read another tenant's data out to us.</para>
    /// </summary>
    private async Task<List<string>> DescribeStorageLinkUsesAsync(
        ApplicationDbContext db, Guid tenantId, Guid linkId, CancellationToken ct)
    {
        List<string> uses = [];

        // Components are Catalog's, so their names and settings come from Catalog's contract,
        // asked as this tenant, rather than from its table.
        IReadOnlyList<EntKube.Contracts.Catalog.InstalledComponent> components =
            await catalog.GetComponentsForTenantAsync(tenantId, ct);

        Dictionary<Guid, EntKube.Contracts.Catalog.InstalledComponent> componentsById =
            components.ToDictionary(c => c.Id);

        // App deployments that have the bucket's keys synced in through a binding. A deployment
        // has no tenant of its own; it is the tenant's through its app's customer.
        List<string> boundDeployments = await db.StorageBindings
            .Where(b => b.StorageLinkId == linkId
                     && b.AppDeploymentId != null
                     && b.AppDeployment!.App.Customer.TenantId == tenantId)
            .Select(b => b.AppDeployment!.Name)
            .ToListAsync(ct);

        foreach (string name in boundDeployments.Order())
        {
            uses.Add($"the app deployment '{name}' through a storage binding");
        }

        // Cluster components bound the same way. Only the tenant's own components can be named,
        // so a binding to anything Catalog does not give us is left out.
        List<Guid> boundComponentIds = await db.StorageBindings
            .Where(b => b.StorageLinkId == linkId && b.ComponentId != null)
            .Select(b => b.ComponentId!.Value)
            .ToListAsync(ct);

        foreach (string described in boundComponentIds
                     .Where(componentsById.ContainsKey)
                     .Select(id => DescribeComponent(componentsById[id]))
                     .Order())
        {
            uses.Add($"{described} through a storage binding");
        }

        // Databases, brokers and realms that write their backups here.
        uses.AddRange(Named("the Postgres cluster", "for backups", await db.CnpgClusters
            .Where(c => c.TenantId == tenantId && c.StorageLinkId == linkId)
            .Select(c => c.Name)
            .ToListAsync(ct)));

        uses.AddRange(Named("the MongoDB cluster", "for backups", await db.MongoClusters
            .Where(c => c.TenantId == tenantId && c.StorageLinkId == linkId)
            .Select(c => c.Name)
            .ToListAsync(ct)));

        uses.AddRange(Named("the RabbitMQ cluster", "for backups", await db.RabbitMQClusters
            .Where(c => c.TenantId == tenantId && c.StorageLinkId == linkId)
            .Select(c => c.Name)
            .ToListAsync(ct)));

        uses.AddRange(Named("the Keycloak realm", "for backups", await db.KeycloakRealms
            .Where(r => r.TenantId == tenantId && r.StorageLinkId == linkId)
            .Select(r => r.RealmName)
            .ToListAsync(ct)));

        // Backups, dumps and snapshots already kept in the bucket, counted per thing they are of.
        uses.AddRange(Kept("backup", "backups", "of the RabbitMQ cluster", await db.RabbitMQBackups
            .Where(b => b.TenantId == tenantId && b.StorageLinkId == linkId)
            .Select(b => b.ClusterName)
            .ToListAsync(ct)));

        uses.AddRange(Kept("backup", "backups", "of the Keycloak realm", await db.KeycloakBackups
            .Where(b => b.TenantId == tenantId && b.StorageLinkId == linkId)
            .Select(b => b.RealmName)
            .ToListAsync(ct)));

        // A dump carries no tenant; it is the tenant's through the registered Postgres server
        // its database lives on.
        uses.AddRange(Kept("Postgres dump", "Postgres dumps", "of the database", await db.RegisteredPostgresDumps
            .Where(d => d.StorageLinkId == linkId
                     && d.RegisteredPostgresDatabase.RegisteredPostgresInstance.TenantId == tenantId)
            .Select(d => d.RegisteredPostgresDatabase.Name)
            .ToListAsync(ct)));

        // Bare-metal clusters are known by their Kubernetes cluster's name, and an etcd snapshot
        // by the bare-metal cluster it was taken of — both joined as this tenant's.
        IQueryable<KubernetesCluster> ourClusters = db.KubernetesClusters.Where(k => k.TenantId == tenantId);
        IQueryable<BareMetalCluster> ourBareMetal = db.BareMetalClusters.Where(b => b.TenantId == tenantId);

        uses.AddRange(Kept("etcd snapshot", "etcd snapshots", "of the cluster", await db.EtcdSnapshots
            .Where(s => s.StorageLinkId == linkId)
            .Join(ourBareMetal, s => s.BareMetalClusterId, b => b.Id, (s, b) => b.ClusterId)
            .Join(ourClusters, id => id, k => k.Id, (id, k) => k.Name)
            .ToListAsync(ct)));

        // Things that write into the bucket as they run.
        foreach (Guid componentId in (await db.HarborComponentConfigs
                     .Where(h => h.TenantId == tenantId && h.StorageLinkId == linkId)
                     .Select(h => h.ClusterComponentId)
                     .ToListAsync(ct)))
        {
            string registry = componentsById.TryGetValue(componentId, out EntKube.Contracts.Catalog.InstalledComponent? harbor)
                ? $"the Harbor registry '{harbor.Name}' on cluster '{harbor.ClusterName}'"
                : "a Harbor registry";

            uses.Add($"{registry} for its image storage");
        }

        uses.AddRange(Named("the Elasticsearch cluster", "for snapshots", await db.ElasticsearchClusters
            .Where(c => c.TenantId == tenantId && c.SnapshotStorageLinkId == linkId)
            .Select(c => c.Name)
            .ToListAsync(ct)));

        uses.AddRange(Named("the bare-metal cluster", "for etcd snapshots", await ourBareMetal
            .Where(b => b.SnapshotStorageLinkId == linkId)
            .Join(ourClusters, b => b.ClusterId, k => k.Id, (b, k) => k.Name)
            .ToListAsync(ct)));

        uses.AddRange(Named("the mail server", "for message storage", await db.StalwartComponentConfigs
            .Where(s => s.TenantId == tenantId && s.BlobStorageLinkId == linkId)
            .Select(s => s.DisplayName ?? s.Hostname)
            .ToListAsync(ct)));

        if (await db.TelemetryStorageSettings.AnyAsync(s => s.TenantId == tenantId && s.StorageLinkId == linkId, ct))
        {
            uses.Add("this tenant's telemetry storage (logs, traces and RUM)");
        }

        if (await db.SupportAttachmentSettings.AnyAsync(s => s.TenantId == tenantId && s.StorageLinkId == linkId, ct))
        {
            uses.Add("support ticket attachments, which are kept in it");
        }

        // Only attachments that actually reached the bucket are lost with it; one that was never
        // stored has nothing there to lose.
        int storedAttachments = await db.TicketAttachments
            .CountAsync(a => a.TenantId == tenantId && a.StorageLinkId == linkId && a.Stored, ct);

        if (storedAttachments > 0)
        {
            uses.Add($"{Counted(storedAttachments, "ticket attachment", "ticket attachments")} kept in it");
        }

        // Components that keep the link in their own configuration rather than in a table.
        foreach (string described in components
                     .Where(c => ConfigurationNamesStorageLink(c.Configuration, linkId))
                     .Select(DescribeComponent)
                     .Order())
        {
            uses.Add($"{described} for its storage");
        }

        return uses;
    }

    /// <summary>"the Postgres cluster 'orders' for backups", one line per name.</summary>
    private static IEnumerable<string> Named(string what, string why, List<string> names)
        => names.Order().Select(name => $"{what} '{name}' {why}");

    /// <summary>"2 backups of the RabbitMQ cluster 'events' kept in it", one line per owner.</summary>
    private static IEnumerable<string> Kept(string one, string many, string of, List<string> owners)
        => owners
            .GroupBy(owner => owner)
            .OrderBy(group => group.Key)
            .Select(group => $"{Counted(group.Count(), one, many)} {of} '{group.Key}' kept in it");

    private static string Counted(int count, string one, string many)
        => count == 1 ? $"1 {one}" : $"{count} {many}";

    private static string DescribeComponent(EntKube.Contracts.Catalog.InstalledComponent installed)
        => $"the component '{installed.Name}' on cluster '{installed.ClusterName}'";

    /// <summary>
    /// Whether a component's stored configuration names this link as where it writes. Loki,
    /// Mimir, Tempo and Velero all keep it as a top-level <c>StorageLinkId</c>. Configuration
    /// that is not JSON names nothing.
    /// </summary>
    private static bool ConfigurationNamesStorageLink(string? configuration, Guid linkId)
    {
        if (string.IsNullOrWhiteSpace(configuration))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(configuration);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "StorageLinkId", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(property.Value.GetString(), out Guid named)
                    && named == linkId)
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ──────── Cleura S3 Bucket Provisioning ────────

    /// <summary>
    /// Provisions a new Cleura S3 bucket end-to-end:
    /// 1. Authenticates via OpenStack Keystone
    /// 2. Creates EC2 credentials (S3 access/secret key)
    /// 3. Creates the bucket via the S3 API
    /// 4. Stores the credentials in the vault
    /// 5. Creates a StorageLink record
    ///
    /// The user specifies the bucket name; the OpenStack connection provides
    /// the authentication details and region.
    /// </summary>
    public async Task<StorageLink> ProvisionCleuraS3BucketAsync(
        Guid tenantId,
        Guid environmentId,
        Guid openStackConnectionId,
        string bucketName,
        string? displayName,
        string? notes,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // The environment is checked first, because the next step creates a real bucket in a
        // real project: a refusal that arrived after Keystone had made it would leave a bucket
        // behind that no link in EntKube points at.
        await EnsureOwnEnvironmentAsync(db, tenantId, environmentId, ct);

        // Load the OpenStack connection — under this tenant, so another tenant's project is
        // never the one asked to make the bucket.

        OpenStackConnection connection = await db.OpenStackConnections
            .FirstOrDefaultAsync(c => c.Id == openStackConnectionId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("OpenStack connection not found.");

        // Provision the bucket via OpenStack (Keystone auth → EC2 creds → S3 create).

        CleuraS3ProvisionResult result = await openStackS3.CreateBucketAsync(
            tenantId, connection, bucketName, ct);

        // Create the storage link with the provisioned details.

        StorageLink link = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EnvironmentId = environmentId,
            Provider = StorageProvider.CleuraS3,
            Name = displayName ?? bucketName,
            Endpoint = result.Endpoint,
            BucketName = result.BucketName,
            Region = result.Region,
            Notes = notes,
            OpenStackConnectionId = openStackConnectionId
        };

        db.StorageLinks.Add(link);
        await db.SaveChangesAsync(ct);

        // Store the generated S3 credentials and connection info in the vault.
        // These secrets are the full set needed by any app or component to use the bucket.

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "ACCESS_KEY", result.AccessKey, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "SECRET_KEY", result.SecretKey, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "ENDPOINT", result.Endpoint, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "BUCKET_NAME", result.BucketName, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "REGION", result.Region, ct);

        return link;
    }

    // ──────── CubeFS Bucket Provisioning ────────

    /// <summary>
    /// Provisions an S3 bucket on a cluster-hosted CubeFS object gateway and registers it
    /// as a <see cref="StorageProvider.CubeFS"/> storage link. The bucket is created through
    /// CubeFS's S3-compatible gateway (reached via the K8s API-server proxy, like MinIO) using
    /// the supplied CubeFS user credentials, which are then stored in the vault so any app,
    /// component, or telemetry backend can consume it through the standard storage-link rails.
    /// </summary>
    /// <param name="componentId">The installed CubeFS <c>ClusterComponent</c> (used to resolve the cluster kubeconfig).</param>
    /// <param name="endpoint">Cluster-internal ObjectNode service URL, e.g. "http://objectnode.cubefs-system.svc.cluster.local:17410".</param>
    public async Task<StorageLink> ProvisionCubeFSBucketAsync(
        Guid tenantId,
        Guid environmentId,
        Guid componentId,
        string endpoint,
        string accessKey,
        string secretKey,
        string bucketName,
        string? displayName,
        string? notes,
        CancellationToken ct = default)
    {
        // Before anything is written, make sure the component is this tenant's CubeFS and that
        // EntKube holds a way into its cluster. The link's component later decides whose cluster
        // the gateway is reached through, so a stranger's id, or one we cannot reach, stops here.

        await ResolveCubeFSComponentAsync(tenantId, componentId, ct);

        StorageLink link = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EnvironmentId = environmentId,
            Provider = StorageProvider.CubeFS,
            Name = displayName ?? bucketName,
            Endpoint = endpoint,
            BucketName = bucketName,
            Region = "us-east-1", // CubeFS ignores region; a value is required by the S3 client.
            Notes = notes,
            ComponentId = componentId
        };

        // Make the bucket FIRST, and only then remember it. The link used to be recorded and its
        // keys vaulted before the gateway was asked, so a refusal left a link to a bucket that did
        // not exist, with live-looking credentials for anything bound to it. Making it first means
        // a failure has nothing to undo — which is simpler and safer than writing everything and
        // then trying to take it back (a clean-up that can itself fail). It only works because the
        // gateway can be reached with the keys we were handed: the link above is not saved, but it
        // already names the component and endpoint that decide which cluster the call goes through.

        try
        {
            await (makeCubeFsBucket ?? MakeCubeFSBucketAsync)(link, accessKey, secretKey, ct);
        }
        catch (Amazon.S3.AmazonS3Exception ex) when (
            ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
            // A retry, or a bucket made earlier: it exists, so the link may point at it.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Anything else means there is no bucket. Nothing has been written yet, and the
            // operator is told so, along with what the gateway said.
            throw new InvalidOperationException(
                $"The bucket '{bucketName}' was not created on CubeFS, so nothing was saved: {ex.Message}", ex);
        }

        // The bucket is there. Now record the link, and put the keys that reach it in the vault —
        // the full set any app or component bound to this link will be given.

        using (ApplicationDbContext db = dbFactory.CreateDbContext())
        {
            db.StorageLinks.Add(link);
            await db.SaveChangesAsync(ct);
        }

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "ACCESS_KEY", accessKey, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "SECRET_KEY", secretKey, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "ENDPOINT", endpoint, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "BUCKET_NAME", bucketName, ct);
        await vaultService.SetStorageLinkSecretAsync(tenantId, link.Id, "REGION", link.Region!, ct);

        return link;
    }

    /// <summary>
    /// The real gateway call behind <see cref="CubeFsBucketMaker"/>: an S3 PutBucket through the
    /// Kubernetes API-server proxy of the link's cluster, signed with the keys we were handed —
    /// not read back from the vault, because at this point nothing has been vaulted yet.
    /// </summary>
    private async Task MakeCubeFSBucketAsync(
        StorageLink link, string accessKey, string secretKey, CancellationToken ct)
    {
        (Amazon.S3.AmazonS3Client s3, IDisposable? cleanup) =
            await storageClientFactory.CreateClientAsync(link, accessKey, secretKey, ct);

        try
        {
            await s3.PutBucketAsync(new Amazon.S3.Model.PutBucketRequest { BucketName = link.BucketName }, ct);
        }
        finally
        {
            s3.Dispose();
            cleanup?.Dispose();
        }
    }

    /// <summary>
    /// Finds the CubeFS component a bucket is being made on, and the way into its cluster.
    /// Refuses, with a message saying nothing was saved, when the component is not this tenant's,
    /// is not CubeFS, or sits on a cluster EntKube holds no kubeconfig for.
    /// </summary>
    private async Task<(EntKube.Contracts.Catalog.InstalledComponent Component, EntKube.Web.Services.Clusters.IClusterClient Cluster)>
        ResolveCubeFSComponentAsync(Guid tenantId, Guid componentId, CancellationToken ct)
    {
        const string NothingSaved = "The bucket was not created and nothing was saved.";

        // The catalog only answers about this tenant's components, so another tenant's id comes
        // back as "not found" — the same answer as an id that never existed.

        EntKube.Contracts.Catalog.InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, componentId, ct)
            ?? throw new InvalidOperationException($"CubeFS component not found. {NothingSaved}");

        // Ours, but it must actually be CubeFS: a link pointed at some other component would send
        // the gateway calls to whichever cluster that component happens to live on.

        if (!string.Equals(component.Name, "cubefs", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Component '{component.Name}' is not a CubeFS component. {NothingSaved}");
        }

        // And we need a way into its cluster. Without one the gateway cannot be reached, and the
        // client would otherwise fall back to dialling the cluster-internal URL directly.

        EntKube.Web.Services.Clusters.IClusterClient cluster =
            await clusterClients.ForAsync(tenantId, component.ClusterId, ct)
            ?? throw new InvalidOperationException(
                $"CubeFS component's cluster has no kubeconfig, so its object gateway cannot be reached. {NothingSaved}");

        return (component, cluster);
    }

    /// <summary>
    /// Zero-touch backup target: mints a fresh CubeFS object-store user on the cluster's CubeFS
    /// master, then provisions a bucket for it and registers a <see cref="StorageProvider.CubeFS"/>
    /// storage link — all without any pre-existing credentials. This is what lets a freshly
    /// provisioned cluster wire Velero to CubeFS with nothing supplied by the operator.
    ///
    /// The CubeFS master API is reached through the Kubernetes API-server service proxy (same
    /// mechanism as the object gateway). The access/secret keys are generated here and passed to
    /// the master so we know them regardless of the master's response shape; on a resumed run the
    /// user already exists and its stored keys are read back via <c>/user/info</c>.
    /// </summary>
    public async Task<StorageLink> ProvisionCubeFSBackupTargetAsync(
        Guid tenantId, Guid environmentId, Guid cubefsComponentId, string bucketName,
        string? displayName = null, string? notes = null, CancellationToken ct = default)
    {
        // The same refusals as a bucket made by hand: this tenant's CubeFS, on a cluster we can reach.

        (EntKube.Contracts.Catalog.InstalledComponent component, EntKube.Web.Services.Clusters.IClusterClient clusterAccess) =
            await ResolveCubeFSComponentAsync(tenantId, cubefsComponentId, ct);

        string ns = string.IsNullOrWhiteSpace(component.Namespace) ? "cubefs-system" : component.Namespace;
        string endpoint = $"http://{CubeFsObjectNodeService}.{ns}.svc.cluster.local:{CubeFsObjectNodePort}";

        // Mint (or read back) a dedicated object user for this backup target.
        (string accessKey, string secretKey) = await MintCubeFSObjectUserAsync(
            clusterAccess, ns, bucketName, CubeFsMasterService, CubeFsMasterPort, ct);

        return await ProvisionCubeFSBucketAsync(
            tenantId, environmentId, cubefsComponentId, endpoint, accessKey, secretKey, bucketName,
            displayName ?? bucketName, notes, ct);
    }

    /// <summary>
    /// Creates a CubeFS object-store user (or returns the existing one's keys) via the CubeFS
    /// master API, proxied through the Kubernetes API server. CubeFS requires access keys to be
    /// 16 chars and secret keys 32 chars; we generate compliant keys and pass them on create so
    /// the caller always knows them. Idempotent: a "user already exists" response falls back to
    /// <c>/user/info</c> to read the persisted keys.
    /// </summary>
    private static async Task<(string AccessKey, string SecretKey)> MintCubeFSObjectUserAsync(
        EntKube.Web.Services.Clusters.IClusterClient clusterAccess, string masterNamespace,
        string userId, string masterService, int masterPort, CancellationToken ct)
    {
        using Kubernetes k8s = clusterAccess.CreateSdkClient();
        // The master client-facing service is reached via the K8s API-server service proxy.
        string proxyBase =
            $"{k8s.BaseUri.ToString().TrimEnd('/')}/api/v1/namespaces/{masterNamespace}/services/{masterService}:{masterPort}/proxy";

        string accessKey = GenerateCubeFsKey(16);
        string secretKey = GenerateCubeFsKey(32);

        // type 3 = a normal (non-admin) object-store user.
        string createBody = JsonSerializer.Serialize(new
        {
            id = userId,
            type = 3,
            access_key = accessKey,
            secret_key = secretKey,
        });

        using HttpContent content = new StringContent(createBody, Encoding.UTF8, "application/json");
        using HttpResponseMessage createResp = await k8s.HttpClient.PostAsync($"{proxyBase}/user/create", content, ct);
        string createJson = await createResp.Content.ReadAsStringAsync(ct);

        using JsonDocument createDoc = JsonDocument.Parse(createJson);
        int code = createDoc.RootElement.TryGetProperty("code", out JsonElement codeEl) ? codeEl.GetInt32() : -1;

        if (createResp.IsSuccessStatusCode && code == 0)
        {
            // Trust the keys we supplied (the response echoes them under data).
            return (accessKey, secretKey);
        }

        // Already exists (or the master rejected our keys) — read the persisted user back.
        using HttpResponseMessage infoResp = await k8s.HttpClient.GetAsync(
            $"{proxyBase}/user/info?user={Uri.EscapeDataString(userId)}", ct);
        string infoJson = await infoResp.Content.ReadAsStringAsync(ct);
        using JsonDocument infoDoc = JsonDocument.Parse(infoJson);

        if (infoResp.IsSuccessStatusCode
            && infoDoc.RootElement.TryGetProperty("data", out JsonElement data)
            && data.TryGetProperty("access_key", out JsonElement ak)
            && data.TryGetProperty("secret_key", out JsonElement sk))
        {
            return (ak.GetString() ?? accessKey, sk.GetString() ?? secretKey);
        }

        throw new InvalidOperationException(
            $"CubeFS user provisioning failed (create code {code}): {createJson.Trim()}");
    }

    private static readonly char[] CubeFsKeyAlphabet =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

    private static string GenerateCubeFsKey(int length)
    {
        char[] buffer = new char[length];
        byte[] randomBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);
        for (int i = 0; i < length; i++)
            buffer[i] = CubeFsKeyAlphabet[randomBytes[i] % CubeFsKeyAlphabet.Length];
        return new string(buffer);
    }

    // ──────── Cleura S3 Bucket Management ────────

    /// <summary>
    /// Lists all buckets accessible by the credentials stored for a given storage link.
    /// This shows what buckets exist under the project — useful for verifying
    /// provisioning and discovering buckets created outside EntKube.
    /// </summary>
    public async Task<List<S3BucketInfo>> ListCleuraS3BucketsAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        StorageLink link = await GetCleuraLinkOrThrowAsync(tenantId, linkId, ct);

        // Prefer the Swift API (via the stored OpenStack connection) because it
        // enumerates all project containers, whereas S3 ListBuckets scopes to the
        // specific EC2 credential's RGW user and often returns an empty list.

        if (link.OpenStackConnectionId.HasValue)
        {
            using ApplicationDbContext db = dbFactory.CreateDbContext();

            // Only the link's own tenant's connection counts. A link that somehow carries a
            // stranger's connection id must not authenticate against their project or leave
            // through their egress; it is treated as having no connection and falls back to
            // the stored EC2 credentials below.
            OpenStackConnection? connection = await db.OpenStackConnections
                .FirstOrDefaultAsync(c => c.Id == link.OpenStackConnectionId.Value && c.TenantId == link.TenantId, ct);

            if (connection is not null)
            {
                string? password = await vaultService.GetOpenStackSecretValueAsync(
                    tenantId, connection.Id, "OS_PASSWORD", ct);

                if (!string.IsNullOrEmpty(password))
                {
                    return await openStackS3.ListBucketsViaSwiftAsync(connection, password, ct);
                }
            }
        }

        // Fallback: use the stored EC2 credentials with the S3 API.

        (string accessKey, string secretKey) = await GetStoredCredentialsAsync(tenantId, linkId, ct);

        return await openStackS3.ListBucketsAsync(
            link.Endpoint ?? "", accessKey, secretKey, link.Region ?? "",
            await ResolveOpenStackEgressAsync(link, ct), ct);
    }

    /// <summary>
    /// Deletes a Cleura S3 bucket and removes the associated StorageLink.
    /// The bucket must be empty. This is a destructive operation — the bucket
    /// and all its metadata in EntKube will be permanently removed.
    /// </summary>
    public async Task DeleteCleuraS3BucketAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        StorageLink link = await GetCleuraLinkOrThrowAsync(tenantId, linkId, ct);

        // The bucket goes first and the link second, so the in-use question has to be asked
        // before either. Asked any later, the refusal would arrive after the data was gone.
        using (ApplicationDbContext db = dbFactory.CreateDbContext())
        {
            await RefuseWhileStorageLinkInUseAsync(db, tenantId, link, ct);
        }

        // Only attempt S3 deletion when we have all the connection details.
        // If any field is missing the bucket may not exist (or was never fully provisioned),
        // so we fall through and clean up the DB record regardless.

        if (!string.IsNullOrEmpty(link.Endpoint)
            && !string.IsNullOrEmpty(link.BucketName)
            && !string.IsNullOrEmpty(link.Region))
        {
            string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, linkId, "ACCESS_KEY", ct);
            string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, linkId, "SECRET_KEY", ct);

            if (!string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey))
            {
                await openStackS3.DeleteBucketAsync(
                    link.Endpoint, accessKey, secretKey, link.BucketName, link.Region,
                    await ResolveOpenStackEgressAsync(link, ct), ct);
            }
            // If credentials are missing the bucket cannot be deleted via the S3 API,
            // but we still remove the StorageLink record so the link can be cleaned up.
        }

        // Remove the StorageLink and vault secrets.

        await DeleteStorageLinkAsync(tenantId, linkId, ct);
    }

    /// <summary>
    /// Lists all buckets accessible with the stored credentials for any S3-compatible link (MinIO or Cleura).
    /// MinIO links are proxied through the Kubernetes API server; Cleura uses the S3 API directly.
    /// </summary>
    public async Task<List<S3BucketInfo>> ListS3BucketsAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        StorageLink link = await GetS3LinkOrThrowAsync(tenantId, linkId, ct);
        (string accessKey, string secretKey) = await GetStoredCredentialsAsync(tenantId, linkId, ct);
        string? kubeconfig = await ResolveMinioKubeconfigAsync(link, ct);

        if (kubeconfig is not null && link.Endpoint is not null)
        {
            ProxiedS3Client? proxied = await KubernetesS3Proxy.OpenAsync(kubeconfig, link.Endpoint, accessKey, secretKey, ct: ct);
            if (proxied is not null)
            {
                using var _ = proxied;
                try
                {
                    Amazon.S3.Model.ListBucketsResponse resp = await proxied.S3.ListBucketsAsync(ct);
                    return (resp.Buckets ?? [])
                        .Select(b => new S3BucketInfo { Name = b.BucketName ?? "", CreatedAt = b.CreationDate.GetValueOrDefault() })
                        .ToList();
                }
                catch (Amazon.S3.AmazonS3Exception s3ex)
                {
                    throw new InvalidOperationException(
                        $"MinIO S3 error [{(int)s3ex.StatusCode} {s3ex.ErrorCode}]: {s3ex.Message}", s3ex);
                }
            }
        }

        return await openStackS3.ListBucketsAsync(
            link.Endpoint ?? "", accessKey, secretKey, link.Region ?? "us-east-1",
            await ResolveOpenStackEgressAsync(link, ct), ct);
    }

    /// <summary>
    /// Gets the CORS configuration for an S3-compatible bucket (MinIO or Cleura).
    /// Returns null if no CORS configuration exists.
    /// </summary>
    public async Task<List<S3CorsRule>?> GetBucketCorsAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        StorageLink link = await GetS3LinkOrThrowAsync(tenantId, linkId, ct);
        (string accessKey, string secretKey) = await GetStoredCredentialsAsync(tenantId, linkId, ct);
        string? kubeconfig = await ResolveMinioKubeconfigAsync(link, ct);

        if (kubeconfig is not null && link.Endpoint is not null)
        {
            ProxiedS3Client? proxied = await KubernetesS3Proxy.OpenAsync(kubeconfig, link.Endpoint, accessKey, secretKey, ct: ct);
            if (proxied is not null)
            {
                using var _ = proxied;
                return await openStackS3.GetBucketCorsAsync(proxied.S3, link.BucketName!, ct);
            }
        }

        return await openStackS3.GetBucketCorsAsync(
            link.Endpoint!, accessKey, secretKey, link.BucketName!, link.Region!,
            await ResolveOpenStackEgressAsync(link, ct), ct);
    }

    /// <summary>
    /// Sets the CORS configuration for an S3-compatible bucket (MinIO or Cleura).
    /// Pass an empty list to remove all CORS rules.
    /// </summary>
    public async Task SetBucketCorsAsync(
        Guid tenantId, Guid linkId, List<S3CorsRule> rules, CancellationToken ct = default)
    {
        StorageLink link = await GetS3LinkOrThrowAsync(tenantId, linkId, ct);
        (string accessKey, string secretKey) = await GetStoredCredentialsAsync(tenantId, linkId, ct);
        string? kubeconfig = await ResolveMinioKubeconfigAsync(link, ct);

        if (kubeconfig is not null && link.Endpoint is not null)
        {
            ProxiedS3Client? proxied = await KubernetesS3Proxy.OpenAsync(kubeconfig, link.Endpoint, accessKey, secretKey, ct: ct);
            if (proxied is not null)
            {
                using var _ = proxied;
                await openStackS3.SetBucketCorsAsync(proxied.S3, link.BucketName!, rules, ct);
                return;
            }
        }

        await openStackS3.SetBucketCorsAsync(
            link.Endpoint!, accessKey, secretKey, link.BucketName!, link.Region!, rules,
            await ResolveOpenStackEgressAsync(link, ct), ct);
    }

    /// <summary>
    /// Gets the bucket policy as a JSON string for an S3-compatible link (MinIO or Cleura).
    /// Returns null if no policy is set.
    /// </summary>
    public async Task<string?> GetBucketPolicyAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        StorageLink link = await GetS3LinkOrThrowAsync(tenantId, linkId, ct);
        (string accessKey, string secretKey) = await GetStoredCredentialsAsync(tenantId, linkId, ct);
        string? kubeconfig = await ResolveMinioKubeconfigAsync(link, ct);

        if (kubeconfig is not null && link.Endpoint is not null)
        {
            ProxiedS3Client? proxied = await KubernetesS3Proxy.OpenAsync(kubeconfig, link.Endpoint, accessKey, secretKey, ct: ct);
            if (proxied is not null)
            {
                using var _ = proxied;
                return await openStackS3.GetBucketPolicyAsync(proxied.S3, link.BucketName!, ct);
            }
        }

        return await openStackS3.GetBucketPolicyAsync(
            link.Endpoint!, accessKey, secretKey, link.BucketName!, link.Region!,
            await ResolveOpenStackEgressAsync(link, ct), ct);
    }

    /// <summary>
    /// Sets the bucket policy from a JSON string for an S3-compatible link (MinIO or Cleura).
    /// Pass null to remove the policy.
    /// </summary>
    public async Task SetBucketPolicyAsync(
        Guid tenantId, Guid linkId, string? policyJson, CancellationToken ct = default)
    {
        StorageLink link = await GetS3LinkOrThrowAsync(tenantId, linkId, ct);
        (string accessKey, string secretKey) = await GetStoredCredentialsAsync(tenantId, linkId, ct);
        string? kubeconfig = await ResolveMinioKubeconfigAsync(link, ct);

        if (kubeconfig is not null && link.Endpoint is not null)
        {
            ProxiedS3Client? proxied = await KubernetesS3Proxy.OpenAsync(kubeconfig, link.Endpoint, accessKey, secretKey, ct: ct);
            if (proxied is not null)
            {
                using var _ = proxied;
                await openStackS3.SetBucketPolicyAsync(proxied.S3, link.BucketName!, policyJson, ct);
                return;
            }
        }

        await openStackS3.SetBucketPolicyAsync(
            link.Endpoint!, accessKey, secretKey, link.BucketName!, link.Region!, policyJson,
            await ResolveOpenStackEgressAsync(link, ct), ct);
    }

    /// <summary>
    /// Gives a Cleura S3 storage link a new pair of EC2 keys, and delivers them to every app
    /// bound to the link.
    ///
    /// <para>The rotation once stopped at the vault. Every bound app kept the keys in its own
    /// Secret, so the operator believed the old keys were retired while every app went on using
    /// them. Now each bound deployment is synced, and a deployment that could not be reached is
    /// named in the error, which says the keys did change.</para>
    ///
    /// <para>⚠️ The old credential is not revoked. Keystone is asked for a new one and nothing
    /// deletes the old, so the old keys keep working. That is what makes a failed delivery
    /// harmless today; revoking them belongs after every app has the new ones.</para>
    /// </summary>
    public async Task RotateCleuraS3CredentialsAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        StorageLink link = await db.StorageLinks
            .FirstOrDefaultAsync(l => l.Id == linkId && l.TenantId == tenantId && l.Provider == StorageProvider.CleuraS3, ct)
            ?? throw new InvalidOperationException("Cleura S3 storage link not found.");

        OpenStackConnection connection = await db.OpenStackConnections
            .FirstOrDefaultAsync(c => c.Id == link.OpenStackConnectionId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("OpenStack connection not found.");

        // Keystone makes the new pair, and it is checked against the bucket before anything else
        // happens. The old credential is left as it is, so the keys every app holds still work.

        (string newAccessKey, string newSecretKey) = await openStackS3.RotateCredentialsAsync(
            tenantId, connection, link.BucketName!, ct);

        // The vault takes both keys in one save. Written one at a time, a refusal between them
        // left the new access key beside the old secret key, a pair no credential has. If the
        // vault refuses, it keeps the old pair, which still works, and nothing is delivered.

        try
        {
            await vaultService.SetStorageLinkSecretsAsync(tenantId, linkId, new Dictionary<string, string>
            {
                ["ACCESS_KEY"] = newAccessKey,
                ["SECRET_KEY"] = newSecretKey,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The vault did not store the new keys of '{link.Name}' ({ex.GetBaseException().Message}), "
                + "so nothing changed: the vault and every app keep the old keys, which still work.", ex);
        }

        // Then the keys go where the old ones were: the Secret of every deployment bound to this
        // link. A binding has no tenant of its own, so it is this tenant's when its deployment's
        // cluster is, the same test the sync makes. A binding with sync turned off is a record
        // only; its app is given keys by hand.

        List<(Guid BindingId, string App, string Namespace)> bound = (await db.Set<StorageBinding>()
            .Where(b => b.StorageLinkId == linkId && b.SyncEnabled && b.AppDeploymentId.HasValue
                     && b.AppDeployment!.Cluster.TenantId == tenantId)
            .Select(b => new { b.Id, App = b.AppDeployment!.App.Name, b.AppDeployment.Namespace })
            .ToListAsync(ct))
            .Select(b => (b.Id, b.App, b.Namespace))
            .ToList();

        // Each deployment on its own: an unreachable cluster costs its own apps the new keys, not
        // everyone's. All of it is one press of "Rotate", so the operator is asked once; each
        // sync's own operation nests inside this one.

        using IDisposable? operation = gate?.BeginOperation("deliver rotated storage keys to bound apps");

        List<string> missed = [];

        foreach ((Guid bindingId, string app, string ns) in bound)
        {
            try
            {
                await SyncStorageBindingAsync(tenantId, bindingId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                missed.Add($"'{app}' in {ns} ({ex.Message})");
            }
        }

        // The keys did change. An app that missed them needs a sync, not another rotation,
        // which would only make yet another pair and miss the same app again.

        if (missed.Count > 0)
        {
            throw new StorageKeysNotDeliveredException(
                $"The keys of '{link.Name}' were changed and stored, but did not reach {string.Join(", ", missed)}. "
                + "Those apps still hold the old keys; sync their storage credentials to deliver the new ones. "
                + "Rotating again is not needed.");
        }
    }

    // ──────── Private Helpers ────────

    /// <summary>
    /// Returns the egress transport configured on the link's OpenStack connection,
    /// or null when the link has no connection (MinIO, AWS, Azure, CubeFS) or the
    /// connection talks to OpenStack directly.
    ///
    /// Needed because the bucket-management calls authenticate with stored EC2
    /// credentials rather than a Keystone session, so there is no session to
    /// inherit the proxy from.
    /// </summary>
    private async Task<ResolvedEgress?> ResolveOpenStackEgressAsync(
        StorageLink link, CancellationToken ct)
    {
        if (!link.OpenStackConnectionId.HasValue)
        {
            return null;
        }

        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // The connection is looked up under the link's own tenant. Another tenant's connection
        // is the same as no connection at all: their proxy, relay or egress agent is never
        // the way our bucket traffic leaves.
        OpenStackConnection? connection = await db.OpenStackConnections
            .FirstOrDefaultAsync(c => c.Id == link.OpenStackConnectionId.Value && c.TenantId == link.TenantId, ct);

        return connection is null ? null : await keystone.ResolveEgressAsync(connection, ct);
    }

    /// <summary>
    /// Refuses an environment id that is not one of this tenant's. Every caller that files a
    /// link under an environment asks this before writing, so a public caller cannot file our
    /// bucket under somebody else's environment.
    /// </summary>
    private static async Task EnsureOwnEnvironmentAsync(
        ApplicationDbContext db, Guid tenantId, Guid environmentId, CancellationToken ct)
    {
        bool owned = await db.Set<Data.Environment>()
            .AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);

        if (!owned)
        {
            throw new InvalidOperationException("Environment not found.");
        }
    }

    /// <summary>
    /// Refuses an OpenStack connection id that is not one of this tenant's. The message matches
    /// the one provisioning already gives, so the Storage tab shows the same words either way.
    /// </summary>
    private static async Task EnsureOwnOpenStackConnectionAsync(
        ApplicationDbContext db, Guid tenantId, Guid openStackConnectionId, CancellationToken ct)
    {
        bool owned = await db.OpenStackConnections
            .AnyAsync(c => c.Id == openStackConnectionId && c.TenantId == tenantId, ct);

        if (!owned)
        {
            throw new InvalidOperationException("OpenStack connection not found.");
        }
    }

    /// <summary>
    /// Loads a Cleura S3 StorageLink or throws if not found.
    /// </summary>
    private async Task<StorageLink> GetCleuraLinkOrThrowAsync(
        Guid tenantId, Guid linkId, CancellationToken ct)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.StorageLinks
            .FirstOrDefaultAsync(l => l.Id == linkId && l.TenantId == tenantId && l.Provider == StorageProvider.CleuraS3, ct)
            ?? throw new InvalidOperationException("Cleura S3 storage link not found.");
    }

    /// <summary>
    /// Loads any S3-compatible StorageLink (MinIO or CleuraS3) or throws if not found.
    /// For MinIO links, Component and its Cluster are included so the kubeconfig is available.
    /// </summary>
    private async Task<StorageLink> GetS3LinkOrThrowAsync(
        Guid tenantId, Guid linkId, CancellationToken ct)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.StorageLinks
            .Include(l => l.Component).ThenInclude(c => c!.Cluster)
            .FirstOrDefaultAsync(l => l.Id == linkId && l.TenantId == tenantId
                && (l.Provider == StorageProvider.CleuraS3
                    || l.Provider == StorageProvider.MinIO
                    || l.Provider == StorageProvider.CubeFS), ct)
            ?? throw new InvalidOperationException("S3-compatible storage link not found.");
    }

    /// <summary>
    /// Returns the kubeconfig for the cluster that hosts a cluster-local S3 gateway
    /// (MinIO or CubeFS). First checks the eagerly-loaded Component → Cluster navigation
    /// (set for links registered after ComponentId tracking was added). Falls back to a
    /// DB query for older links where ComponentId is null, matching by tenant + the
    /// gateway component namespace derived from the stored internal endpoint.
    /// Returns null for external (non-cluster-hosted) links.
    /// </summary>
    private async Task<string?> ResolveMinioKubeconfigAsync(StorageLink link, CancellationToken ct)
    {
        if (link.Provider is not (StorageProvider.MinIO or StorageProvider.CubeFS))
        {
            return null;
        }

        // Only proxy through K8s for internal cluster-local endpoints.
        // External endpoints are reached directly — no proxy needed.
        (string Service, string Namespace, int Port)? parsed = KubernetesS3Proxy.ParseInternalServiceUrl(link.Endpoint ?? "");

        if (parsed is null)
        {
            return null;
        }

        // Fast path: ComponentId was set at registration time. But the cluster that component
        // sits on must be the link's own tenant's — the kubeconfig is materialised under the
        // cluster's tenant, not ours, so without this check a link carrying a stranger's
        // component id would have its S3 calls proxied with their cluster credential. A
        // foreign component is treated as if the link had none: we fall through to the same
        // tenant-scoped search that older links use, which can only find our own clusters.
        KubernetesCluster? linkedCluster = link.Component?.Cluster;
        string? kubeconfig = linkedCluster?.TenantId == link.TenantId ? linkedCluster?.Kubeconfig : null;

        if (!string.IsNullOrWhiteSpace(kubeconfig))
        {
            return kubeconfig;
        }

        // Fallback for links registered before ComponentId tracking.
        // Use the namespace from the internal endpoint to find a matching cluster.
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        IQueryable<ClusterComponent> query = db.ClusterComponents
            .Include(c => c.Cluster)
            .Where(c => c.Cluster.TenantId == link.TenantId
                && (c.Name == "minio-operator" || c.Name == "minio" || c.Name == "cubefs")
                && c.Status == ComponentStatus.Installed
                && c.Cluster.KubeconfigSecretId != null);

        // Prefer the component whose namespace matches the endpoint namespace. The endpoint was
        // already parsed above (an unparseable one never gets this far), so this always applies.
        string endpointNamespace = parsed.Value.Namespace;
        query = query.OrderByDescending(c => c.Namespace == endpointNamespace);

        ClusterComponent? component = await query.FirstOrDefaultAsync(ct);
        return component?.Cluster?.Kubeconfig;
    }

    /// <summary>
    /// Returns the stored S3 credentials for a storage link. Returns empty strings when not found.
    /// Used by other services (e.g. HarborService) to read credentials without a vault error.
    /// </summary>
    public async Task<(string AccessKey, string SecretKey)> GetStoredCredentialsInternalAsync(
        Guid tenantId, Guid linkId, CancellationToken ct = default)
    {
        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, linkId, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, linkId, "SECRET_KEY", ct);
        return (accessKey ?? "", secretKey ?? "");
    }

    /// <summary>
    /// Retrieves the stored S3 credentials (access/secret key) from vault for a storage link.
    /// </summary>
    private async Task<(string AccessKey, string SecretKey)> GetStoredCredentialsAsync(
        Guid tenantId, Guid linkId, CancellationToken ct)
    {
        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, linkId, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, linkId, "SECRET_KEY", ct);

        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            throw new InvalidOperationException(
                "S3 credentials not found in vault. The credentials may need to be re-provisioned.");
        }

        return (accessKey, secretKey);
    }

    /// <summary>
    /// Gets the list of environments for a tenant (for the UI dropdown).
    /// </summary>
    public async Task<List<Data.Environment>> GetEnvironmentsAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Set<Data.Environment>()
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.Name)
            .ToListAsync(ct);
    }

    // ──────── OpenStack Connections ────────

    /// <summary>
    /// Lists all OpenStack connections for a tenant.
    /// These are required for Cleura S3 storage management.
    /// </summary>
    public async Task<List<OpenStackConnection>> GetOpenStackConnectionsAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.OpenStackConnections
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Creates a new OpenStack connection and stores the password in the vault.
    /// The connection enables managing Cleura S3 buckets and credentials via
    /// the OpenStack API (Keystone auth → Swift/S3 operations).
    /// </summary>
    public async Task<OpenStackConnection> CreateOpenStackConnectionAsync(
        Guid tenantId,
        string name,
        string authUrl,
        string? region,
        string? projectName,
        string? projectId,
        string? userDomainName,
        string? projectDomainName,
        string? username,
        string? password,
        string? s3Endpoint,
        string? proxyUrl,
        string? proxyUsername,
        string? proxyPassword,
        Guid? routeViaClusterId,
        Guid? routeViaAgentId,
        CancellationToken ct = default)
    {
        // Fail fast on a malformed proxy rather than storing a value that only
        // breaks later, at the first call to the cloud.
        proxyUrl = NormalizeProxyUrl(proxyUrl);

        using ApplicationDbContext db = dbFactory.CreateDbContext();

        OpenStackConnection connection = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            AuthUrl = authUrl,
            Region = region,
            ProjectName = projectName,
            ProjectId = projectId,
            UserDomainName = userDomainName,
            ProjectDomainName = projectDomainName,
            Username = username,
            S3Endpoint = string.IsNullOrWhiteSpace(s3Endpoint) ? null : s3Endpoint.Trim().TrimEnd('/'),
            ProxyUrl = proxyUrl,
            ProxyUsername = proxyUsername,
            RouteViaClusterId = routeViaClusterId,
            RouteViaAgentId = routeViaAgentId
        };

        db.OpenStackConnections.Add(connection);
        await db.SaveChangesAsync(ct);

        // Store the password in the vault, keyed by the connection ID.

        if (!string.IsNullOrWhiteSpace(password) || !string.IsNullOrWhiteSpace(proxyPassword))
        {
            await vaultService.InitializeVaultAsync(tenantId, ct);
        }

        if (!string.IsNullOrWhiteSpace(password))
        {
            await vaultService.SetOpenStackSecretAsync(tenantId, connection.Id, "OS_PASSWORD", password, ct);
        }

        if (!string.IsNullOrWhiteSpace(proxyPassword))
        {
            await vaultService.SetOpenStackSecretAsync(
                tenantId, connection.Id, OpenStackKeystoneClient.ProxyPasswordSecretName, proxyPassword, ct);
        }

        return connection;
    }

    /// <summary>
    /// Updates an OpenStack connection's metadata. Password is updated
    /// separately via the vault if provided.
    /// </summary>
    public async Task UpdateOpenStackConnectionAsync(
        Guid connectionId,
        string name,
        string authUrl,
        string? region,
        string? projectName,
        string? projectId,
        string? userDomainName,
        string? projectDomainName,
        string? username,
        string? password,
        string? s3Endpoint,
        string? proxyUrl,
        string? proxyUsername,
        string? proxyPassword,
        Guid? routeViaClusterId,
        Guid? routeViaAgentId,
        Guid tenantId,
        CancellationToken ct = default)
    {
        proxyUrl = NormalizeProxyUrl(proxyUrl);

        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // An OpenStack connection holds the cloud credentials, the region and the outbound
        // proxy a tenant's API calls go through. Repointing or deleting somebody else's is the
        // same class of act as the storage-link delete above: a row, no seam, one id.
        OpenStackConnection? connection = await db.OpenStackConnections
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.TenantId == tenantId, ct);

        if (connection is null)
        {
            return;
        }

        connection.Name = name;
        connection.AuthUrl = authUrl;
        connection.Region = region;
        connection.ProjectName = projectName;
        connection.ProjectId = projectId;
        connection.UserDomainName = userDomainName;
        connection.ProjectDomainName = projectDomainName;
        connection.Username = username;
        connection.S3Endpoint = string.IsNullOrWhiteSpace(s3Endpoint) ? null : s3Endpoint.Trim().TrimEnd('/');
        connection.ProxyUrl = proxyUrl;
        connection.ProxyUsername = proxyUsername;
        connection.RouteViaClusterId = routeViaClusterId;
        connection.RouteViaAgentId = routeViaAgentId;
        await db.SaveChangesAsync(ct);

        // Update passwords only when a new one was supplied — an empty field means
        // "leave the stored secret alone", not "clear it".

        if (!string.IsNullOrWhiteSpace(password) || !string.IsNullOrWhiteSpace(proxyPassword))
        {
            await vaultService.InitializeVaultAsync(tenantId, ct);
        }

        if (!string.IsNullOrWhiteSpace(password))
        {
            await vaultService.SetOpenStackSecretAsync(tenantId, connectionId, "OS_PASSWORD", password, ct);
        }

        if (!string.IsNullOrWhiteSpace(proxyPassword))
        {
            await vaultService.SetOpenStackSecretAsync(
                tenantId, connectionId, OpenStackKeystoneClient.ProxyPasswordSecretName, proxyPassword, ct);
        }
    }

    /// <summary>
    /// Validates a user-entered proxy URL and normalizes it (filling in the
    /// default SOCKS port). Returns null for a blank value.
    /// </summary>
    private static string? NormalizeProxyUrl(string? proxyUrl)
        => string.IsNullOrWhiteSpace(proxyUrl)
            ? null
            : OpenStackHttpFactory.ParseProxyUri(proxyUrl).ToString().TrimEnd('/');

    /// <summary>
    /// Registers an egress agent and returns the enrolment token, which is shown
    /// once and never stored — only its hash is kept, so the database holds
    /// nothing that could impersonate the agent.
    /// </summary>
    public async Task<(EgressAgent Agent, string Token)> CreateEgressAgentAsync(
        Guid tenantId, string name, string? description, CancellationToken ct = default)
    {
        string token = AgentRegistry.GenerateToken();

        EgressAgent agent = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            Description = description,
            TokenHash = AgentRegistry.HashToken(token)
        };

        using ApplicationDbContext db = dbFactory.CreateDbContext();
        db.EgressAgents.Add(agent);
        await db.SaveChangesAsync(ct);

        return (agent, token);
    }

    /// <summary>Egress agents registered for this tenant.</summary>
    public async Task<List<EgressAgent>> GetEgressAgentsAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.EgressAgents
            .Where(a => a.TenantId == tenantId)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);
    }

    /// <summary>Whether an agent currently has a link open. Live state, not persisted.</summary>
    public bool IsEgressAgentConnected(Guid agentId) => agentRegistry.IsConnected(agentId);

    /// <summary>Live link details for an agent, or null when it is not connected.</summary>
    public EntKube.Web.Services.Agents.AgentLinkStatus? GetEgressAgentStatus(Guid agentId)
        => agentRegistry.GetStatus(agentId);

    /// <summary>
    /// Deletes an egress agent. Refused while an OpenStack connection still routes
    /// through it, since that would silently break the connection.
    /// </summary>
    public async Task<(bool Deleted, string? Reason)> DeleteEgressAgentAsync(
        Guid tenantId, Guid agentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        EgressAgent? agent = await db.EgressAgents
            .FirstOrDefaultAsync(a => a.Id == agentId && a.TenantId == tenantId, ct);

        if (agent is null) return (false, "Agent not found.");

        int inUse = await db.OpenStackConnections.CountAsync(c => c.RouteViaAgentId == agentId, ct);

        if (inUse > 0)
        {
            return (false,
                $"{inUse} OpenStack connection(s) still route through this agent. "
                + "Point them elsewhere first.");
        }

        db.EgressAgents.Remove(agent);
        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    /// <summary>
    /// Clusters this tenant could route OpenStack traffic through. Only clusters
    /// with a kubeconfig qualify, since reaching the relay goes through the API
    /// server.
    /// </summary>
    public async Task<List<KubernetesCluster>> GetRoutableClustersAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.KubernetesClusters
            .Where(c => c.TenantId == tenantId && c.KubeconfigSecretId != null)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Deploys (or updates) the egress relay on the cluster this connection routes
    /// through, then proves the whole path by authenticating over it.
    ///
    /// The allowlist starts from what we know without talking to the cloud — the
    /// Keystone host and the S3 endpoint — because the relay has to exist before
    /// the first call can be made. Once authenticated, the service catalog names
    /// the remaining hosts (Nova, Neutron, Swift…), so the relay is re-applied with
    /// those included; otherwise the first call to one of them would be dropped by
    /// the very allowlist that makes this safe.
    /// </summary>
    public async Task<(bool Ok, string Message)> DeployEgressRelayAsync(
        Guid tenantId, Guid connectionId, CancellationToken ct = default)
    {
        OpenStackConnection connection;
        EntKube.Web.Services.Clusters.IClusterClient cluster;

        using (ApplicationDbContext db = dbFactory.CreateDbContext())
        {
            OpenStackConnection? found = await db.OpenStackConnections
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.TenantId == tenantId, ct);

            if (found is null)
            {
                return (false, "OpenStack connection not found.");
            }

            if (found.RouteViaClusterId is not { } clusterId)
            {
                return (false, "This connection is not set to route through a cluster.");
            }

            EntKube.Web.Services.Clusters.IClusterClient? reachable = await clusterClients.ForAsync(tenantId, clusterId, ct);

            if (reachable is null)
            {
                return (false, "The selected cluster has no kubeconfig, so EntKube cannot deploy the relay.");
            }

            connection = found;
            cluster = reachable;
        }

        try
        {
            // Before authenticating there is no catalog to consult, so start with
            // what is known and widen once the catalog is available.
            List<string> hosts =
            [
                connection.AuthUrl,
                connection.S3Endpoint ?? OpenStackS3Service.GetS3Endpoint(connection.Region ?? "Kna1")
            ];

            await egressRelay.EnsureAsync(cluster, hosts, ct);
            await WaitForRelayAsync(cluster, ct);

            // Drop any forward from a previous generation of the relay pod.
            egressTunnel.Close(connection.RouteViaClusterId!.Value);

            string? password = await vaultService.GetOpenStackSecretValueAsync(
                tenantId, connectionId, "OS_PASSWORD", ct);

            if (string.IsNullOrWhiteSpace(password))
            {
                return (true, "Relay deployed, but there is no stored password to verify the route with.");
            }

            KeystoneSession session = await keystone.AuthenticateAsync(connection, password, ct);

            // Widen the allowlist to every host the connection will actually use.
            List<string> catalogHosts = [.. hosts, .. OpenStackS3Service.GetRequiredHosts(connection, session)];
            List<string> normalized = ClusterEgressRelay.NormalizeHosts(catalogHosts);

            if (normalized.Count > ClusterEgressRelay.NormalizeHosts(hosts).Count)
            {
                await egressRelay.EnsureAsync(cluster, catalogHosts, ct);
                await WaitForRelayAsync(cluster, ct);
                egressTunnel.Close(connection.RouteViaClusterId.Value);
            }

            return (true,
                $"Relay deployed and verified — authenticated as project {session.ProjectId} "
                + $"through the cluster, allowing {normalized.Count} host(s).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Waits for the relay Deployment to report a ready replica. Without this the
    /// port-forward races the rollout and fails with a confusing "no pods" error.
    /// </summary>
    private async Task WaitForRelayAsync(EntKube.Web.Services.Clusters.IClusterClient cluster, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                string json = await cluster.GetJsonAsync(
                    "deployment", ClusterEgressRelay.Namespace, ct: ct);

                using JsonDocument doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("items", out JsonElement items))
                {
                    foreach (JsonElement item in items.EnumerateArray())
                    {
                        if (item.GetProperty("metadata").GetProperty("name").GetString() == ClusterEgressRelay.Name
                            && item.TryGetProperty("status", out JsonElement status)
                            && status.TryGetProperty("readyReplicas", out JsonElement ready)
                            && ready.GetInt32() >= 1)
                        {
                            return;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Namespace may not have materialized yet — keep waiting.
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        throw new TimeoutException(
            "The egress relay did not become ready within 60s. Check the pods in the "
            + $"'{ClusterEgressRelay.Namespace}' namespace — the image may not be pullable from this cluster.");
    }

    /// <summary>
    /// Authenticates against Keystone to prove the connection works end to end —
    /// including the proxy, when one is configured. Returns a human-readable
    /// result rather than throwing, so the form can show it inline.
    ///
    /// Worth running after setting a proxy: it distinguishes "the allowlist still
    /// rejects us" from "the credentials are wrong" without provisioning anything.
    /// </summary>
    public async Task<(bool Ok, string Message)> TestOpenStackConnectionAsync(
        Guid tenantId, Guid connectionId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        OpenStackConnection? connection = await db.OpenStackConnections
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.TenantId == tenantId, ct);

        if (connection is null)
        {
            return (false, "OpenStack connection not found.");
        }

        string? password = await vaultService.GetOpenStackSecretValueAsync(
            tenantId, connectionId, "OS_PASSWORD", ct);

        if (string.IsNullOrWhiteSpace(password))
        {
            return (false, "No password stored in the vault for this connection.");
        }

        try
        {
            KeystoneSession session = await keystone.AuthenticateAsync(connection, password, ct);

            string route = connection switch
            {
                { RouteViaAgentId: not null } => " via the egress agent",
                { RouteViaClusterId: not null } => " via the cluster egress relay",
                { ProxyUrl: { Length: > 0 } proxy } => $" via {proxy}",
                _ => ""
            };

            // Name the hosts this connection will actually use. When traffic is
            // routed through an agent, these are exactly what its allowlist needs,
            // and finding them out one refused call at a time is miserable.
            string s3Endpoint = OpenStackS3Service.ResolveS3Endpoint(connection, session);
            List<string> hosts = OpenStackS3Service.GetRequiredHosts(connection, session);

            string detail = $"Authenticated{route} — project {session.ProjectId}. "
                + $"S3 endpoint: {s3Endpoint}. "
                + $"Hosts this connection needs to reach: {string.Join(", ", hosts)}";

            if (connection.RouteViaAgentId is not null)
            {
                detail += " — every one of these must be in the agent's AllowedHosts.";
            }

            return (true, detail);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Deletes an OpenStack connection and its vault-stored password.
    /// Fails silently if any storage links still reference this connection.
    /// </summary>
    public async Task<bool> DeleteOpenStackConnectionAsync(
        Guid tenantId, Guid connectionId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Don't delete if storage links depend on this connection.

        bool hasLinks = await db.StorageLinks
            .AnyAsync(s => s.OpenStackConnectionId == connectionId, ct);

        if (hasLinks)
        {
            return false;
        }

        // An OpenStack connection holds the cloud credentials, the region and the outbound
        // proxy a tenant's API calls go through. Repointing or deleting somebody else's is the
        // same class of act as the storage-link delete above: a row, no seam, one id.
        OpenStackConnection? connection = await db.OpenStackConnections
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.TenantId == tenantId, ct);

        if (connection is null)
        {
            return false;
        }

        // Remove vault secret.

        List<VaultSecret> secrets = await vaultService.GetOpenStackSecretsAsync(tenantId, connectionId, ct);

        foreach (VaultSecret secret in secrets)
        {
            await vaultService.DeleteSecretAsync(tenantId, secret.Id, ct);
        }

        db.OpenStackConnections.Remove(connection);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ══════════════════════════════════════════════════════════════
    //  Storage Bindings
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// Binds a storage link to an app deployment. This tells the platform that
    /// the deployment's workload needs access to this storage — so the credentials
    /// should be projected as a Kubernetes Secret in the deployment's namespace.
    ///
    /// When the binding is created, any existing vault secrets for the storage link
    /// are configured for K8s sync (setting the target secret name and namespace).
    /// </summary>
    /// <param name="tenantId">
    /// Whose storage and whose deployment. A binding is what makes the credentials appear as a
    /// Secret in a namespace, and this took two bare ids: our link with their deployment projects
    /// our credentials into their namespace, and their link with our deployment is the same act in
    /// reverse. Both sides are checked before the row is written, because the row is the grant.
    /// </param>
    public async Task<StorageBinding> BindStorageToDeploymentAsync(
        Guid tenantId, Guid storageLinkId, Guid deploymentId, string kubernetesSecretName,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        StorageLink? link = await db.StorageLinks
            .FirstOrDefaultAsync(l => l.Id == storageLinkId && l.TenantId == tenantId, ct);

        // The deployment's tenant travels through its app's customer — AppDeployment has no
        // TenantId of its own.
        AppDeployment? deployment = await db.AppDeployments
            .FirstOrDefaultAsync(
                d => d.Id == deploymentId && d.App.Customer.TenantId == tenantId, ct);

        if (link is null || deployment is null)
        {
            throw new InvalidOperationException(
                "The storage link or the deployment does not belong to this tenant.");
        }

        // Create the binding record linking storage → deployment.

        StorageBinding binding = new()
        {
            Id = Guid.NewGuid(),
            StorageLinkId = storageLinkId,
            AppDeploymentId = deploymentId,
            KubernetesSecretName = kubernetesSecretName
        };

        db.Set<StorageBinding>().Add(binding);
        await db.SaveChangesAsync(ct);

        // Configure the storage link's vault secrets for K8s sync. Both rows were loaded by the
        // guard above, so the namespace this writes into is one this tenant owns.

        await ConfigureSecretsForSyncAsync(
            tenantId, storageLinkId, kubernetesSecretName, deployment.Namespace, ct);

        return binding;
    }

    /// <summary>
    /// Binds a storage link to a cluster component. The credentials will be
    /// projected as a Kubernetes Secret in the component's namespace.
    /// </summary>
    /// <param name="tenantId">
    /// Whose storage. The component read below was already scoped — by the link's own tenant,
    /// which it had to load the link to learn. Now that the caller says whose tenant it is, the
    /// link itself is checked too, and the catalog read uses the caller's tenant rather than one
    /// derived from the row it is authorizing.
    ///
    /// <para>⚠️ That last part is a tidy-up and not a fix: with the link guarded, its tenant and
    /// the caller's are the same value, and putting the derived form back leaves every test green.
    /// The load-bearing change here is the link check — a derived tenant inherits its caller's
    /// scoping, so it was redundant rather than exploitable.</para>
    /// </param>
    public async Task<StorageBinding> BindStorageToComponentAsync(
        Guid tenantId, Guid storageLinkId, Guid componentId, string kubernetesSecretName,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        if (!await db.StorageLinks.AnyAsync(
                l => l.Id == storageLinkId && l.TenantId == tenantId, ct))
        {
            throw new InvalidOperationException(
                "The storage link does not belong to this tenant.");
        }

        // Create the binding record linking storage → component.

        StorageBinding binding = new()
        {
            Id = Guid.NewGuid(),
            StorageLinkId = storageLinkId,
            ComponentId = componentId,
            KubernetesSecretName = kubernetesSecretName
        };

        db.Set<StorageBinding>().Add(binding);
        await db.SaveChangesAsync(ct);

        // Configure vault secrets for K8s sync using the component's namespace.
        //
        // This read used to be FindAsync(componentId) with no tenant at all, so a component id
        // from any tenant in the installation resolved — and its namespace decided where this
        // tenant's storage credentials were synced to. A component that is not this tenant's
        // resolves to nothing, so no sync is configured; the binding row is still written,
        // because that is the caller's own record and not a cluster-facing act.
        EntKube.Contracts.Catalog.InstalledComponent? component =
            await catalog.GetComponentAsync(tenantId, componentId, ct);

        if (component?.Namespace is not null)
        {
            await ConfigureSecretsForSyncAsync(
                tenantId, storageLinkId, kubernetesSecretName, component.Namespace, ct);
        }

        return binding;
    }

    /// <summary>
    /// Returns all storage bindings for a deployment, including the linked StorageLink
    /// so the UI can display which storage providers are connected.
    /// </summary>
    /// <param name="tenantId">
    /// Whose deployment. A binding row names the Kubernetes Secret the credentials land in and
    /// the backing cluster, so listing them for an arbitrary deployment id describes another
    /// tenant's wiring. <c>PortalSecretsDetail</c> — a customer-facing panel — calls this by id.
    /// </param>
    public async Task<List<StorageBinding>> GetBindingsForDeploymentAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Set<StorageBinding>()
            .Include(b => b.StorageLink)
            // StorageBinding carries no TenantId, so the scope travels through the deployment.
            .Where(b => b.AppDeploymentId == deploymentId
                     && b.AppDeployment!.App.Customer.TenantId == tenantId)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Returns all storage bindings for a cluster component.
    /// </summary>
    /// <param name="tenantId">
    /// Whose component. The subject here is the component, and whose a component is belongs to
    /// Catalog — so it is asked, not joined.
    ///
    /// <para>⚠️ The first draft scoped this with <c>b.Component!.Cluster.TenantId == tenantId</c>
    /// and <c>CatalogContractAdoptionTests</c> rejected it: a navigation into
    /// <c>ClusterComponents</c> is the same coupling as querying that table directly, and this
    /// service is not Catalog. A tenant predicate written through another module's tables buys
    /// authorization at the price of the seam. Asking the contract gives the same refusal and
    /// leaves the module boundary intact.</para>
    /// </param>
    public async Task<List<StorageBinding>> GetBindingsForComponentAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        if (await catalog.GetComponentAsync(tenantId, componentId, ct) is null)
        {
            return [];
        }

        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Set<StorageBinding>()
            .Include(b => b.StorageLink)
            // The component was resolved as this tenant above, so its bindings are theirs.
            .Where(b => b.ComponentId == componentId)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Removes a storage binding, once the bucket's keys are out of the app's Secret. When unbound,
    /// the vault secrets for the storage link have their K8s sync disabled — the platform will no
    /// longer project credentials into the workload's namespace.
    ///
    /// <para>Returns false when there is no such binding of this tenant's. Throws
    /// <see cref="InvalidOperationException"/> when the keys could not be taken out: the binding is
    /// then kept exactly as it was, and the message says why.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose binding. Unbinding disables the K8s sync on the link's secrets, so with a bare id
    /// one tenant could cut the credential projection out from under another's workload — a
    /// deletion dressed as a configuration change, and the page the id comes from is the portal.
    /// </param>
    public async Task<bool> UnbindStorageAsync(
        Guid tenantId, Guid bindingId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // The binding must be this tenant's: its link, and — for an app's binding — the cluster the
        // keys are taken out of.
        StorageBinding? binding = await db.Set<StorageBinding>()
            .Include(b => b.StorageLink)
            .Include(b => b.AppDeployment)
            .FirstOrDefaultAsync(
                b => b.Id == bindingId && b.StorageLink.TenantId == tenantId
                  && (b.AppDeploymentId == null || b.AppDeployment!.Cluster.TenantId == tenantId), ct);

        if (binding is null)
        {
            return false;
        }

        // The binding handed the app the link's access key and secret key, and those belong to the
        // link, not to the app: a link can carry a whole MinIO tenant's keys or an OpenStack
        // project's, which open other customers' buckets too. So what undoes the binding is taking
        // them back out of the app. Until they are out, the app can still reach the bucket, and the
        // binding is kept rather than shown gone; the operator is told why.
        //
        // A component binding has nothing to take out. The sync writes keys only for an app's
        // binding; a component's binding only ever set the link's vault entries to sync, and turning
        // that off below is the whole of its undoing — so it unbinds without reaching a cluster.

        if (binding.AppDeployment is not null)
        {
            await TakeKeysOutOfAppAsync(tenantId, binding, binding.AppDeployment, db, ct);
        }

        // Disable K8s sync on the storage link's secrets since this binding is going away.

        await DisableSecretsForSyncAsync(binding.StorageLink.TenantId, binding.StorageLinkId, ct);

        db.Set<StorageBinding>().Remove(binding);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Takes an app binding's keys out of the app's Secret, or throws with the reason the binding
    /// has to be kept.
    /// </summary>
    private async Task TakeKeysOutOfAppAsync(
        Guid tenantId, StorageBinding binding, AppDeployment deployment, ApplicationDbContext db, CancellationToken ct)
    {
        // First, who else writes into this Secret. The storage writer owns the STORAGE_* names in
        // it, not one binding's copy of them, so two storage bindings into the same Secret share
        // those keys, and the Secret holds whichever of them synced last.

        List<StorageBinding> sharing = await db.Set<StorageBinding>().AsNoTracking()
            .Where(b => b.Id != binding.Id
                     && b.KubernetesSecretName == binding.KubernetesSecretName
                     && b.AppDeployment!.ClusterId == deployment.ClusterId
                     && b.AppDeployment!.Namespace == deployment.Namespace
                     && b.AppDeployment!.Cluster.TenantId == tenantId
                     && b.StorageLink.TenantId == tenantId)
            .ToListAsync(ct);

        // Another binding of the same bucket hands the app these very keys. They are still its to
        // hold, and taking them out would cut off an app that is still bound.

        if (sharing.Any(b => b.StorageLinkId == binding.StorageLinkId))
        {
            return;
        }

        try
        {
            if (sharing.Count > 0)
            {
                // Another bucket's binding shares the Secret, so the keys in it may be ours or its.
                // Writing its keys again settles it: ours are written over, and the app keeps the
                // bucket it is still bound to, with no moment in between when it has none.
                StorageBinding survivor = sharing
                    .OrderByDescending(b => b.LastSyncedAt)
                    .ThenByDescending(b => b.CreatedAt)
                    .First();

                await SyncStorageBindingAsync(tenantId, survivor.Id, ct);
            }
            else
            {
                // Nobody else's: the storage keys come out, and only those — the binding may share
                // the app's own Secret, and deleting the object would take the app's secrets too.
                EntKube.Web.Services.Clusters.IClusterClient clusterAccess =
                    await clusterClients.ForAsync(tenantId, deployment.ClusterId, ct)
                    ?? throw new InvalidOperationException("The deployment's cluster has no kubeconfig.");

                await EntKube.Web.Services.Clusters.SharedSecretKeys.RemoveAsync(
                    clusterAccess, binding.KubernetesSecretName, deployment.Namespace,
                    EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Storage,
                    $"Remove storage credentials from '{binding.KubernetesSecretName}' in {deployment.Namespace}",
                    ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The storage credentials could not be taken out of '{binding.KubernetesSecretName}' in "
                + $"{deployment.Namespace}, so the binding is kept: the app still holds keys that open the bucket. "
                + ex.Message, ex);
        }
    }

    // ──────── Internal ────────

    /// <summary>
    /// Marks all vault secrets for a storage link to sync to K8s with the
    /// given secret name and namespace.
    /// </summary>
    /// <summary>
    /// Pushes storage credentials for a deployment binding into its Kubernetes namespace.
    /// Writes ACCESS_KEY, SECRET_KEY and the static metadata (endpoint, bucket, region)
    /// into a single K8s Secret named by <see cref="StorageBinding.KubernetesSecretName"/>.
    /// </summary>
    public async Task SyncStorageBindingAsync(
        Guid tenantId, Guid bindingId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Scoped to the tenant. It was not: the binding was found by id alone and only the vault
        // reads below used the tenant, so a binding id from another tenant resolved and had its
        // deployment's cluster written to. The seam would refuse the credential a moment later,
        // but with a message about a missing kubeconfig rather than about whose binding it is.
        StorageBinding binding = await db.Set<StorageBinding>()
            .Include(b => b.StorageLink)
            .Include(b => b.AppDeployment!).ThenInclude(d => d.Cluster)
            .FirstOrDefaultAsync(
                b => b.Id == bindingId && b.AppDeploymentId.HasValue
                  && b.AppDeployment!.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Storage binding not found.");

        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(
            tenantId, binding.StorageLinkId, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(
            tenantId, binding.StorageLinkId, "SECRET_KEY", ct);

        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
            throw new InvalidOperationException("Storage credentials not found in vault.");

        StorageLink link = binding.StorageLink;
        AppDeployment deployment = binding.AppDeployment!;
        string ns = deployment.Namespace;

        EntKube.Web.Services.Clusters.IClusterClient clusterAccess =
            await clusterClients.ForAsync(tenantId, deployment.ClusterId, ct)
            ?? throw new InvalidOperationException(
                "The deployment's cluster has no kubeconfig, so storage credentials cannot be synced.");

        // One action, one acknowledgment: creating the namespace and writing the credentials into
        // it are halves of the same sync.
        using IDisposable? operation = gate?.BeginOperation("sync storage credentials into an app namespace");

        await clusterAccess.EnsureNamespaceAsync(ns, ct);

        // Named keys, not a whole Secret: a binding may share the app's own Secret on purpose,
        // and an apply deletes whatever the object's shared last-applied annotation named.
        // See IKubernetesClientFactory.MergeSecretKeysAsync.
        await EntKube.Web.Services.Clusters.SharedSecretKeys.WriteAsync(
            clusterAccess, binding.KubernetesSecretName, ns,
            EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Storage,
            CredentialKeys(accessKey, secretKey, link),
            summary: $"Sync storage credentials into '{binding.KubernetesSecretName}' in {ns}",
            ct: ct);

        binding.LastSyncedAt = DateTime.UtcNow;
        using ApplicationDbContext db2 = dbFactory.CreateDbContext();
        db2.Set<StorageBinding>().Update(binding);
        await db2.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The keys a storage binding writes into its app's Secret. One builder for the sync and for the
    /// portal's view of it, so the two cannot drift apart.
    /// </summary>
    public static Dictionary<string, string?> CredentialKeys(string? accessKey, string? secretKey, StorageLink link) => new()
    {
        ["STORAGE_ACCESS_KEY"] = accessKey,
        ["STORAGE_SECRET_KEY"] = secretKey,
        ["STORAGE_ENDPOINT"] = link.Endpoint ?? "",
        ["STORAGE_BUCKET"] = link.BucketName ?? "",
        ["STORAGE_REGION"] = link.Region ?? "",
    };

    /// <summary>
    /// What a storage binding hands its app, for the customer portal to show: the keys
    /// <see cref="SyncStorageBindingAsync"/> writes, from the same vault entries and the same
    /// <see cref="CredentialKeys"/>.
    ///
    /// <para>Null unless the binding is on one of this app's deployments, on this tenant's cluster,
    /// and its storage link is this tenant's. A key missing from the vault is shown as missing,
    /// with a notice, because the sync refuses to run without it.</para>
    ///
    /// <para><b>The secret key is never shown.</b> It belongs to the storage link, which may be a
    /// whole MinIO tenant's or OpenStack project's credential reaching other customers' buckets.</para>
    /// </summary>
    public async Task<AppConnection?> ConnectionForAppAsync(
        Guid tenantId, Guid appId, Guid bindingId, CancellationToken ct = default)
    {
        // First, the binding. It carries no tenant of its own, so the tenant is reached through
        // the deployment's cluster — as the sync does — and the link must be the tenant's too.

        using ApplicationDbContext db = dbFactory.CreateDbContext();

        StorageBinding? binding = await db.Set<StorageBinding>().AsNoTracking()
            .Include(b => b.StorageLink)
            .Include(b => b.AppDeployment!).ThenInclude(d => d.Cluster)
            .FirstOrDefaultAsync(
                b => b.Id == bindingId && b.AppDeploymentId.HasValue
                  && b.AppDeployment!.AppId == appId
                  && b.AppDeployment!.Cluster.TenantId == tenantId
                  && b.StorageLink.TenantId == tenantId, ct);

        if (binding is null)
        {
            return null;
        }

        // Then the two credentials, from the link's vault entries, and the keys built from them.

        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(
            tenantId, binding.StorageLinkId, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(
            tenantId, binding.StorageLinkId, "SECRET_KEY", ct);

        Dictionary<string, string?> keys = CredentialKeys(
            string.IsNullOrWhiteSpace(accessKey) ? null : accessKey,
            null,
            binding.StorageLink);

        // The secret key is never shown. The keys belong to the storage link, not to the app: a
        // link can carry a whole MinIO tenant's keys or an OpenStack project's, which open other
        // customers' buckets too. The access key says which credential the app was handed.

        List<string> notices =
        [
            "The secret key is not shown here, because a storage credential can reach more than this app's bucket. "
            + "The access key shows which credential the app has.",
        ];

        if (keys["STORAGE_ACCESS_KEY"] is null || string.IsNullOrWhiteSpace(secretKey))
        {
            notices.Add("The bucket's access key or secret key is not in the vault, so the app cannot be synced. "
                      + "Ask your service provider.");
        }

        return new AppConnection(
            binding.KubernetesSecretName, binding.AppDeployment!.Namespace, keys, string.Join(" ", notices));
    }

    private static string B64(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private async Task ConfigureSecretsForSyncAsync(
        Guid tenantId, Guid storageLinkId, string secretName, string ns, CancellationToken ct)
    {
        List<VaultSecret> secrets = await vaultService.GetStorageLinkSecretsAsync(tenantId, storageLinkId, ct);

        foreach (VaultSecret secret in secrets)
        {
            await vaultService.ConfigureKubernetesSyncAsync(tenantId, secret.Id, true, secretName, ns, ct);
        }
    }

    /// <summary>
    /// Disables K8s sync on all vault secrets for a storage link.
    /// </summary>
    private async Task DisableSecretsForSyncAsync(
        Guid tenantId, Guid storageLinkId, CancellationToken ct)
    {
        List<VaultSecret> secrets = await vaultService.GetStorageLinkSecretsAsync(tenantId, storageLinkId, ct);

        foreach (VaultSecret secret in secrets)
        {
            await vaultService.ConfigureKubernetesSyncAsync(tenantId, secret.Id, false, null, null, ct);
        }
    }

    private static Kubernetes CreateClient(string kubeconfig)
    {
        using MemoryStream stream = new(System.Text.Encoding.UTF8.GetBytes(kubeconfig));
        KubernetesClientConfiguration config = KubernetesClientConfiguration.BuildConfigFromConfigFile(stream);
        return new Kubernetes(config);
    }
}

/// <summary>
/// A storage link's keys were changed and stored, but some bound apps did not get them. Not a
/// failed rotation: the page says the keys changed and which apps to sync, so the operator does
/// not rotate again.
/// </summary>
public sealed class StorageKeysNotDeliveredException(string message) : InvalidOperationException(message);

/// <summary>
/// A storage link was not deleted because something still uses it; the message names every user.
/// Nothing changed, and trying again changes nothing until those users are moved or removed.
/// </summary>
public sealed class StorageLinkInUseException(string message) : InvalidOperationException(message);
