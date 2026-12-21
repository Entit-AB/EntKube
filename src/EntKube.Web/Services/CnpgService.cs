using EntKube.Web.Services.ClusterChanges;
using System.Security.Cryptography;
using System.Text;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Manages the full lifecycle of CloudNativePG clusters — from creation through
/// backup, restore, upgrade, database management, and deletion. Each operation
/// translates high-level intent into Kubernetes CRD manifests applied to the
/// cluster where the CNPG operator is running.
///
/// The service owns the CnpgCluster, CnpgDatabase, and CnpgBackup records in the
/// database. It coordinates with VaultService to store database credentials and
/// tag them for Kubernetes sync so applications can consume them as K8s Secrets.
/// </summary>
public class CnpgService(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    VaultService vaultService,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.Delivery.IDeliveryApi delivery,
    EntKube.Web.Services.ClusterChanges.IClusterChangeGate gate,
    Microsoft.Extensions.Logging.ILogger<CnpgService>? logger = null)
{
    /// <summary>Where a choice made on an answer that could not be had is said. The container always gives one.</summary>
    private readonly Microsoft.Extensions.Logging.ILogger log =
        logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CnpgService>.Instance;

    /// <summary>
    /// A client for one of the tenant's clusters, or a refusal that says why.
    ///
    /// <para>Everything here used to read the cluster row's stored credential and hand it to
    /// the factory. Going through <see cref="Clusters.IClusterClientFactory"/>
    /// keeps it inside Fleet, and makes the tenant part of the question rather than something
    /// each call site remembered to filter on. See docs/decomposition.md §4.0.1.</para>
    /// </summary>
    private async Task<Clusters.IClusterClient> ClusterFor(
        Guid tenantId, Guid clusterId, CancellationToken ct)
        => await clusters.ForAsync(tenantId, clusterId, ct)
           ?? throw new InvalidOperationException(
               "The cluster has no stored kubeconfig, or does not belong to this tenant, "
               + "so nothing can be applied to it.");

    /// <summary>
    /// Whether the monitor engine's own PodMonitor for this database stands on the cluster right now
    /// (<c>entkube-cnpg-&lt;name&gt;</c>, ours by the planner's own rule, <see cref="ScrapeMonitors.ScrapeMonitorIdentity.Stands"/>):
    /// the one case in which the
    /// operator's own PodMonitor may be switched off. See <see cref="EngineMonitorOnCluster"/> for why this
    /// question, and not whether EntKube's Prometheus serves the cluster.
    ///
    /// <para><b>The handover, step by step.</b> Where EntKube's Prometheus selects the operator's PodMonitor,
    /// the planner sees the database covered and never makes ours, so this answers false and the operator's
    /// stays on and goes on scraping. Where it does not select it (an older kube-prometheus-stack that selects
    /// by its release label), the planner makes ours, and the next re-apply (the drift banner, a backup's
    /// re-apply, an upgrade) finds it here and switches the operator's off; until then the unselected
    /// operator's monitor beside ours doubles nothing. Where the planner makes nothing (no catalog Prometheus,
    /// sharded, ambiguous, a selector it cannot read), nothing of ours stands and a working monitor is never
    /// removed. Where ours outlives the catalog's Prometheus, it still stands, so the operator's is not turned
    /// back on beside it.</para>
    ///
    /// <para><b>Asked before anything is written.</b> A failed read propagates: neither value is safe to
    /// write blind (one may double the scrape, the other may end it), so the action fails whole rather than
    /// half-done. The drift check reports Unknown and the backup skips only its re-apply.</para>
    /// </summary>
    private static async Task<bool> EnginesPodMonitorStandsAsync(
        Clusters.IClusterClient client, string name, string ns, CancellationToken ct)
    {
        ScrapeMonitors.MonitorSpec ours = EngineMonitorOnCluster.ForPostgres(name, ns);

        // No PodMonitor kind, nothing of ours: an answer, and nothing more is asked.
        if (!await EngineMonitorOnCluster.KindIsServedAsync(client, ours.Identity.Kind, ct)) return false;

        // Ours by the function the planner keeps and prunes by, asked of what the cluster lists, so a monitor the
        // planner would keep is one this hands over to, and one it would not is not.
        return ScrapeMonitors.ScrapeMonitorIdentity.Stands(
            await EngineMonitorOnCluster.ListAsync(client, ours.Identity.Kind, ours.Identity.Namespace, ct),
            ours, client.ClusterId);
    }

    /// <summary>The one line of <c>spec.monitoring</c> both Cluster builders write.</summary>
    private static string PodMonitorLine(bool enginesPodMonitorStands)
        => enginesPodMonitorStands ? "    enablePodMonitor: false" : "    enablePodMonitor: true";

    // ──────── Live storage ────────

    /// <summary>
    /// Reads the storage a CNPG cluster has right now: the Cluster resource's
    /// <c>spec.storage</c>, every claim labelled with the cluster, each claim's bound volume and
    /// the storage class. Each read is best-effort; the snapshot says what it managed to see.
    /// Returns null only when neither the Cluster resource nor any claim could be read.
    /// </summary>
    /// <param name="clusterJson">The Cluster resource, when the caller has already fetched it.</param>
    private static async Task<CnpgStorageSnapshot?> ReadLiveStorageAsync(
        Clusters.IClusterClient client, CnpgCluster cnpg, string? clusterJson, CancellationToken ct)
    {
        CnpgStorageSnapshot snapshot = new();

        try
        {
            clusterJson ??= await client.GetJsonAsync(
                $"cluster.postgresql.cnpg.io/{cnpg.Name}", cnpg.Namespace, ct: ct);
            CnpgStorage.ReadClusterSpec(clusterJson, snapshot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The Cluster resource may be gone (mid-restore) or unreadable; the claims may not be.
        }

        try
        {
            snapshot.Volumes = CnpgStorage.ReadClaims(await client.GetJsonAsync(
                "persistentvolumeclaims", cnpg.Namespace, $"cnpg.io/cluster={cnpg.Name}", ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        if (!snapshot.ClusterRead && snapshot.Volumes.Count == 0)
        {
            return null;
        }

        // PersistentVolumes and StorageClasses are cluster-scoped, and a namespace-scoped
        // kubeconfig may not read them. They are shown when they can be, never required.
        for (int i = 0; i < snapshot.Volumes.Count; i++)
        {
            CnpgVolumeInfo volume = snapshot.Volumes[i];

            if (volume.VolumeName is null)
            {
                continue;
            }

            try
            {
                string? capacity = CnpgStorage.ReadVolumeCapacity(await client.GetJsonAsync(
                    $"persistentvolume/{volume.VolumeName}", "", ct: ct));
                snapshot.Volumes[i] = volume with { VolumeCapacity = capacity };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        snapshot.StorageClass ??= snapshot.Volumes.FirstOrDefault(v => v.IsData)?.StorageClass;

        if (snapshot.StorageClass is not null)
        {
            try
            {
                snapshot.AllowVolumeExpansion = CnpgStorage.ReadAllowVolumeExpansion(
                    await client.GetJsonAsync($"storageclass/{snapshot.StorageClass}", "", ct: ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        return snapshot;
    }

    /// <summary>
    /// Brings the stored <see cref="CnpgCluster.StorageSize"/> into line with the cluster before
    /// anything is built from it, and saves the correction.
    ///
    /// <para><b>Every path that builds a Cluster manifest calls this first.</b> The manifest
    /// carries <c>spec.storage.size</c>, CNPG refuses a manifest that shrinks it, and volumes
    /// grown outside EntKube left the stored value behind — so a 300Gi cluster recorded as 50Gi
    /// could not be backed up, upgraded or re-applied.</para>
    ///
    /// <para>When the cluster cannot be read the stored value stands: the action will usually
    /// fail on the same unreachable cluster anyway, and an unread size is no reason to guess.</para>
    /// </summary>
    /// <param name="db">The context <paramref name="cnpg"/> is tracked by.</param>
    private async Task<CnpgStorageSnapshot?> AlignStorageSizeAsync(
        DataServicesDbContext db, CnpgCluster cnpg, Clusters.IClusterClient client,
        CancellationToken ct, string? clusterJson = null)
    {
        CnpgStorageSnapshot? snapshot = await ReadLiveStorageAsync(client, cnpg, clusterJson, ct);
        string? live = snapshot?.EffectiveSize;

        if (live is not null && !string.Equals(live, cnpg.StorageSize, StringComparison.Ordinal))
        {
            cnpg.StorageSize = live;
            await db.SaveChangesAsync(ct);
        }

        return snapshot;
    }

    /// <summary>
    /// Grows a CNPG cluster's data volumes to <paramref name="newSize"/>.
    ///
    /// <para>Only <c>spec.storage.size</c> is patched — nothing else about the cluster is
    /// rewritten, which matters for clusters registered from an existing deployment. CNPG then
    /// resizes each instance's claim online (<c>resizeInUseVolumes</c>), provided the storage
    /// class allows expansion.</para>
    ///
    /// <para>Refused, before anything is written, when the size is not larger than what the
    /// cluster has now (volumes cannot shrink), when the current size cannot be read (no
    /// resizing blind), when CNPG is told not to resize volumes in use, or when the storage
    /// class does not allow expansion.</para>
    /// </summary>
    public async Task<CnpgStorageSnapshot> ExpandStorageAsync(
        Guid tenantId, Guid cnpgClusterId, string newSize, CancellationToken ct = default)
    {
        string requested = newSize?.Trim() ?? "";

        if (!CnpgStorage.IsValidSize(requested))
        {
            throw new InvalidOperationException(
                $"'{requested}' is not a storage size. Use a Kubernetes quantity such as 400Gi or 1Ti.");
        }

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);
        CnpgStorageSnapshot? snapshot = await AlignStorageSizeAsync(db, cnpg, client, ct);

        if (snapshot is null || !snapshot.ClusterRead)
        {
            throw new InvalidOperationException(
                $"Could not read the Cluster resource {cnpg.Name} in {cnpg.Namespace}, so its current "
                + "size is unknown. Nothing was changed.");
        }

        string current = snapshot.EffectiveSize ?? cnpg.StorageSize;

        if (CnpgStorage.ToBytes(requested) <= CnpgStorage.ToBytes(current))
        {
            throw new InvalidOperationException(
                $"Storage can only grow: {requested} is not larger than the current {current}.");
        }

        if (!snapshot.ResizeInUseVolumes)
        {
            throw new InvalidOperationException(
                $"{cnpg.Name} sets spec.storage.resizeInUseVolumes: false, so CNPG would not resize "
                + "the existing volumes. Nothing was changed.");
        }

        if (snapshot.AllowVolumeExpansion == false)
        {
            throw new InvalidOperationException(
                $"Storage class '{snapshot.StorageClass}' does not allow volume expansion "
                + "(allowVolumeExpansion is not true). Nothing was changed.");
        }

        using (gate.BeginOperation(
                   $"expand the storage of {cnpg.Name} in {cnpg.Namespace} from {current} to {requested}"))
        {
            await client.PatchJsonAsync(
                "cluster.postgresql.cnpg.io", cnpg.Name, cnpg.Namespace,
                CnpgStorage.BuildResizePatch(requested), ct);
        }

        // Recorded only once the cluster has accepted it, so a refused patch leaves the record
        // matching the cluster.
        cnpg.StorageSize = requested;
        await db.SaveChangesAsync(ct);

        snapshot.SpecSize = requested;
        return snapshot;
    }

    // ──────── Cluster Lifecycle ────────

    /// <summary>
    /// Creates a new managed CNPG cluster. First validates that the CNPG operator
    /// is installed on the target cluster, then generates the Cluster CRD manifest
    /// and applies it to Kubernetes. If a storage link is provided, configures
    /// Barman backup with WAL archiving to the selected S3 bucket.
    /// </summary>
    public async Task<CnpgCluster> CreateClusterAsync(
        Guid tenantId,
        Guid kubernetesClusterId,
        string name,
        string ns,
        int instances,
        string storageSize,
        Guid? storageLinkId,
        string? backupSchedule,
        int retentionDays = 30,
        int maxBackups = 20,
        string postgresVersion = "18",
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        // Verify the CNPG operator is installed on the target cluster.

        // Asked of Catalog rather than of its table. The predicate is unchanged and applied here
        // deliberately: widening "is the operator installed" is not a refactor, it is a different
        // answer, so what moves is where the rows come from and nothing else.
        bool operatorInstalled =
            (await catalog.GetComponentsForClusterAsync(tenantId, kubernetesClusterId, ct))
            .Any(c => c.Name == "cloudnative-pg"
                   && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);

        if (!operatorInstalled)
        {
            throw new InvalidOperationException(
                "CloudNativePG operator is not installed on this cluster. Install it first from the Components tab.");
        }

        // Load the cluster's kubeconfig for applying the manifest.

        KubernetesCluster k8sCluster = await db.KubernetesClusters
            .FirstAsync(k => k.Id == kubernetesClusterId, ct);

        // Load backup storage details if configured.

        StorageLink? storageLink = null;

        if (storageLinkId.HasValue)
        {
            storageLink = await db.StorageLinks
                .FirstOrDefaultAsync(s => s.Id == storageLinkId.Value && s.TenantId == tenantId, ct);
        }

        // Before the record: a question the cluster cannot answer must not leave one behind.
        bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(
            await ClusterFor(tenantId, kubernetesClusterId, ct), name, ns, ct);

        // Create the database record.

        CnpgCluster cnpgCluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            KubernetesClusterId = kubernetesClusterId,
            Name = name,
            Namespace = ns,
            PostgresVersion = string.IsNullOrWhiteSpace(postgresVersion) ? "18" : postgresVersion.Trim(),
            Instances = instances,
            StorageSize = storageSize,
            StorageLinkId = storageLinkId,
            BackupSchedule = backupSchedule,
            RetentionDays = retentionDays,
            MaxBackups = maxBackups,
            Status = CnpgClusterStatus.Creating
        };

        db.CnpgClusters.Add(cnpgCluster);
        await db.SaveChangesAsync(ct);

        // If backup storage is configured, ensure the S3 credentials are synced
        // to Kubernetes so the CNPG operator can access the backup bucket.

        string? s3SecretName = null;

        if (storageLink is not null)
        {
            s3SecretName = $"{name}-s3-credentials";
        }

        // Generate and apply the CNPG Cluster manifest.

        string manifest = BuildClusterManifest(cnpgCluster, storageLink, s3SecretName, enginesPodMonitorStands);

        // Ensure the target namespace exists before applying any resources.

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("create a Postgres cluster");

        await (await ClusterFor(tenantId, k8sCluster.Id, ct)).EnsureNamespaceAsync(ns, ct);

        // Now that the namespace exists, create the S3 credentials Secret.

        if (storageLink is not null && s3SecretName is not null)
        {
            await EnsureStorageSecretsInK8sAsync(
                tenantId, storageLink, s3SecretName, ns,
                await ClusterFor(tenantId, k8sCluster.Id, ct), ct);
        }

        await (await ClusterFor(tenantId, k8sCluster.Id, ct)).ApplyManifestAsync(manifest, ct);

        // If backup storage is configured, apply the ObjectStore then the ScheduledBackup
        // as separate calls so each failure surfaces a precise error.

        if (storageLink is not null && s3SecretName is not null)
        {
            string objectStoreManifest = BuildObjectStoreManifest(name, ns, storageLink, s3SecretName, retentionDays);

            try
            {
                await (await ClusterFor(tenantId, k8sCluster.Id, ct)).ApplyManifestAsync(objectStoreManifest, ct);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("no matches for kind"))
            {
                throw new InvalidOperationException(
                    "Cluster created but the ObjectStore could not be applied — the Barman Cloud Plugin " +
                    "CRD (barmancloud.cnpg.io/ObjectStore) is not available. Ensure the Barman Cloud " +
                    "Plugin toggle is enabled on the CloudNativePG component and CNPG ≥ 1.24 is " +
                    "installed. Then delete and recreate the cluster.");
            }

            if (!string.IsNullOrWhiteSpace(backupSchedule))
            {
                string scheduledBackupManifest = BuildScheduledBackupManifest(name, ns, backupSchedule);

                try
                {
                    await (await ClusterFor(tenantId, k8sCluster.Id, ct)).ApplyManifestAsync(scheduledBackupManifest, ct);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException(
                        $"Cluster and ObjectStore created but the ScheduledBackup could not be applied. " +
                        $"Ensure CNPG ≥ 1.24 is installed and the backup schedule is a valid 6-field " +
                        $"cron expression (e.g. \"0 0 2 * * *\"). kubectl error: {ex.Message}");
                }
            }
        }

        return cnpgCluster;
    }

    /// <summary>
    /// Deletes a managed CNPG cluster from Kubernetes and removes all associated
    /// records (databases, backups, vault secrets).
    /// </summary>
    public async Task DeleteClusterAsync(Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        // Attempt to delete the K8s resources. If the cluster never actually deployed
        // or the K8s API is unreachable, we still proceed with removing the DB record
        // so the user isn't stuck with an un-deletable entry.

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("delete a Postgres cluster");

        try
        {
            await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).DeleteManifestAsync(
                "clusters.postgresql.cnpg.io", cnpg.Name, cnpg.Namespace, ct);

            await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).DeleteManifestAsync(
                "objectstores.barmancloud.cnpg.io", $"{cnpg.Name}-object-store",
                cnpg.Namespace, ct);

            if (!string.IsNullOrWhiteSpace(cnpg.BackupSchedule))
            {
                await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).DeleteManifestAsync(
                    "scheduledbackups.postgresql.cnpg.io", $"{cnpg.Name}-scheduled",
                    cnpg.Namespace, ct);
            }
        }
        catch (Exception)
        {
            // K8s operations failed — the cluster may never have been created,
            // the kubeconfig may be invalid, or the API server is unreachable.
            // We proceed with local cleanup regardless.
        }

        // Remove vault secrets for all databases in this cluster.

        foreach (CnpgDatabase database in cnpg.Databases)
        {
            await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);
        }

        // Remove the cluster record (cascades to databases and backups).

        db.CnpgClusters.Remove(cnpg);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Registers an existing CNPG cluster (already running in Kubernetes) with EntKube.
    /// Reads the live Cluster CRD to discover version, instances, and storage size when
    /// not provided, then creates a database record with IsExternal=true and Status=Running.
    /// No Kubernetes resources are created or modified.
    /// </summary>
    public async Task<CnpgCluster> ImportClusterAsync(
        Guid tenantId,
        Guid kubernetesClusterId,
        string name,
        string ns,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        KubernetesCluster k8sCluster = await db.KubernetesClusters
            .FirstAsync(k => k.Id == kubernetesClusterId, ct);

        // Query the live Cluster CRD to discover its configuration.
        string postgresVersion = "17";
        int instances = 1;
        string storageSize = "10Gi";

        try
        {
            string clusterJson = await (await ClusterFor(tenantId, k8sCluster.Id, ct)).GetJsonAsync(
                $"cluster.postgresql.cnpg.io/{name}", ns, ct: ct);

            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(clusterJson);
            System.Text.Json.JsonElement root = doc.RootElement;

            if (root.TryGetProperty("spec", out System.Text.Json.JsonElement spec))
            {
                // imageName is like "ghcr.io/cloudnative-pg/postgresql:17.2"
                if (spec.TryGetProperty("imageName", out System.Text.Json.JsonElement imgEl))
                {
                    string img = imgEl.GetString() ?? "";
                    int colon = img.LastIndexOf(':');
                    if (colon >= 0)
                    {
                        string tag = img[(colon + 1)..];
                        int dot = tag.IndexOf('.');
                        postgresVersion = dot > 0 ? tag[..dot] : tag;
                    }
                }

                if (spec.TryGetProperty("instances", out System.Text.Json.JsonElement instEl))
                    instances = instEl.GetInt32();

                if (spec.TryGetProperty("storage", out System.Text.Json.JsonElement storEl)
                    && storEl.TryGetProperty("size", out System.Text.Json.JsonElement sizeEl))
                    storageSize = sizeEl.GetString() ?? storageSize;
            }
        }
        catch
        {
            // If the CRD query fails the cluster may not exist or the kubeconfig lacks
            // permission — surface a clear error rather than silently using defaults.
            throw new InvalidOperationException(
                $"Could not read CNPG Cluster '{name}' in namespace '{ns}'. " +
                "Ensure the cluster exists and the kubeconfig has read access to clusters.postgresql.cnpg.io.");
        }

        CnpgCluster cnpgCluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            KubernetesClusterId = kubernetesClusterId,
            Name = name,
            Namespace = ns,
            PostgresVersion = postgresVersion,
            Instances = instances,
            StorageSize = storageSize,
            IsExternal = true,
            Status = CnpgClusterStatus.Running
        };

        db.CnpgClusters.Add(cnpgCluster);
        await db.SaveChangesAsync(ct);

        // Pull the superuser secret into vault so credentials are immediately available.
        try
        {
            await FetchSuperuserCredentialsAsync(tenantId, cnpgCluster.Id, ct);
        }
        catch
        {
            // Non-fatal: the cluster is registered even if the superuser secret is missing
            // (e.g. kubeconfig lacks Secret read access). The user can fetch it manually.
        }

        return cnpgCluster;
    }

    /// <summary>
    /// Removes an externally registered CNPG cluster from EntKube without touching
    /// any Kubernetes resources. Also removes database records and vault secrets for
    /// all databases in the cluster, but does NOT drop databases or roles in PostgreSQL.
    /// </summary>
    public async Task UnregisterClusterAsync(Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        foreach (CnpgDatabase database in cnpg.Databases)
        {
            await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);
        }

        db.CnpgClusters.Remove(cnpg);
        await db.SaveChangesAsync(ct);
    }

    // ──────── Import existing databases ────────

    /// <summary>
    /// Queries the live CNPG cluster primary pod for non-system databases and returns
    /// each database name with its owner role. Uses psql -t -A so output is one
    /// "name|owner" entry per line with no headers.
    /// </summary>
    public async Task<List<(string Name, string Owner)>> DiscoverDatabasesAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        const string sql = """
            SELECT datname || '|' || pg_catalog.pg_get_userbyid(datdba)
            FROM pg_catalog.pg_database
            WHERE datistemplate = false
              AND datname NOT IN ('postgres', 'template0', 'template1')
            ORDER BY datname;
            """;

        string output = await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlInCnpgDatabaseWithOutputAsync(
            cnpg.Name, cnpg.Namespace, "postgres", sql, ChangeIntent.Read, ct);

        List<(string Name, string Owner)> result = [];

        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            int pipe = trimmed.IndexOf('|');
            if (pipe > 0)
                result.Add((trimmed[..pipe], trimmed[(pipe + 1)..]));
        }

        return result;
    }

    /// <summary>
    /// Registers an existing PostgreSQL database (already present in the CNPG cluster)
    /// with EntKube. Creates a CnpgDatabase record with Status=Ready and stores the
    /// provided credentials in vault without running any CREATE DATABASE/ROLE SQL.
    /// </summary>
    public async Task<CnpgDatabase> ImportDatabaseAsync(
        Guid tenantId, Guid cnpgClusterId,
        string databaseName, string ownerRole, string password,
        CancellationToken ct = default)
    {
        // An imported database keeps the names it has on the server, however unusual — but they
        // are stored to be written into SQL later (drop, rotate, grant), so they must be able to
        // stay inside their quotes there.
        PostgresNames.RequireSafeInSql(databaseName, ownerRole);

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = new()
        {
            Id = Guid.NewGuid(),
            CnpgClusterId = cnpg.Id,
            Name = databaseName,
            Owner = ownerRole,
            Status = CnpgDatabaseStatus.Ready
        };

        db.CnpgDatabases.Add(database);
        await db.SaveChangesAsync(ct);

        string k8sSecretName = $"{cnpg.Name}-{databaseName}-credentials";
        string host = $"{cnpg.Name}-rw.{cnpg.Namespace}.svc.cluster.local";

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "HOST", host, k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "PORT", "5432", k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "DATABASE", databaseName, k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "USERNAME", ownerRole, k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "PASSWORD", password, k8sSecretName, cnpg.Namespace, ct);

        return database;
    }

    /// <summary>
    /// Upgrades a CNPG cluster to a new PostgreSQL major version.
    /// Updates the imageName in the Cluster CRD — CNPG handles the rolling upgrade.
    /// </summary>
    public async Task UpgradeClusterAsync(
        Guid tenantId, Guid cnpgClusterId, string targetVersion, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        // CloudNativePG supports zero-downtime rolling updates for minor version
        // changes (e.g. 16.2 → 16.4). A major version (e.g. 16 → 17) changes the data
        // format and needs pg_upgrade, with the cluster offline: that is MajorUpgradeAsync.

        int currentMajor = ExtractMajorVersion(cnpg.PostgresVersion);
        int targetMajor = ExtractMajorVersion(targetVersion);

        if (targetMajor != currentMajor)
        {
            throw new InvalidOperationException(
                $"{currentMajor} → {targetMajor} is a major version upgrade, which takes the cluster offline " +
                "while pg_upgrade runs. Use the major upgrade for it.");
        }

        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);
        bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(client, cnpg.Name, cnpg.Namespace, ct);

        // The manifest carries spec.storage.size; a stale stored size would ask CNPG to shrink.
        await AlignStorageSizeAsync(db, cnpg, client, ct);

        cnpg.PostgresVersion = targetVersion;
        cnpg.Status = CnpgClusterStatus.Upgrading;
        await db.SaveChangesAsync(ct);

        // Re-apply the manifest with the updated version. CNPG will perform a rolling
        // update: replicas first, then switchover to a promoted replica, then update
        // the old primary—zero downtime for clients using the -rw service endpoint.

        string s3SecretName = cnpg.StorageLinkId.HasValue ? $"{cnpg.Name}-s3-credentials" : null!;
        string manifest = BuildClusterManifest(cnpg, cnpg.StorageLink, s3SecretName, enginesPodMonitorStands);

        await client.ApplyManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Triggers a rolling restart of a CNPG cluster. Sets the
    /// <c>kubectl.kubernetes.io/restartedAt</c> annotation on the Cluster resource — the same
    /// mechanism as <c>kubectl cnpg restart</c>. CloudNativePG orchestrates the rollout
    /// (replicas first, then a switchover before recreating the old primary), which also lets
    /// the scheduler re-place pods according to the cluster's anti-affinity.
    /// </summary>
    public async Task RestartClusterAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        string patch =
            $"{{\"metadata\":{{\"annotations\":{{\"kubectl.kubernetes.io/restartedAt\":\"{DateTime.UtcNow:O}\"}}}}}}";

        await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).PatchJsonAsync(
            "cluster.postgresql.cnpg.io", cnpg.Name, cnpg.Namespace, patch,
             ct);
    }

    /// <summary>
    /// How recent a completed backup must be for a major upgrade to go ahead without being told to.
    /// The same rule as the MariaDB upgrade (docs/mysql-mariadb.md).
    /// </summary>
    public static readonly TimeSpan MajorUpgradeBackupWindow = TimeSpan.FromHours(24);

    /// <summary>How often an in-place restore looks whether the deleted cluster's pods and volumes have gone.</summary>
    public TimeSpan InPlaceRestorePoll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long an in-place restore waits for them. Still there then, the restore stops before it
    /// applies a recovery that would race them, and says which are left.
    /// </summary>
    public TimeSpan InPlaceRestoreClearLimit { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long an in-place restore waits, before it deletes anything, for the running cluster's
    /// latest changes to reach the archive. Not there by then, nothing is deleted.
    /// </summary>
    public TimeSpan InPlaceRestoreArchiveLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Upgrades a cluster to a new major PostgreSQL version in place, the way CloudNativePG itself
    /// does it (operator 1.26 and later): the same cluster is given the new major's image, and the
    /// operator shuts it down and runs pg_upgrade on its own volumes. Nothing is deleted, restored
    /// or renamed. If pg_upgrade fails, setting the image back returns the cluster to the old
    /// version: it uses hard links and leaves the old data as it was.
    ///
    /// <para>This replaced an upgrade that restored a backup into a new cluster, renamed it and
    /// deleted the old one. It could never work: a physical backup of one major cannot be started by
    /// the next, and the steps were not waited for, so the final cluster was made from nothing and
    /// came up empty (reproduced on kind, see CnpgLiveTests).</para>
    ///
    /// <para>The way it goes:</para>
    /// <list type="number">
    /// <item>A way back must exist: a completed backup from the last 24 hours, which CloudNativePG
    /// strongly recommends before an in-place upgrade. Without one the upgrade is refused before
    /// anything is written, unless <paramref name="withoutRecentBackup"/> says to go ahead anyway.
    /// It does not take one itself: a large database can take hours to back up, and the operator
    /// can take one first and come back.</item>
    /// <item>The cluster is written with the new image and a new archive name ("{name}-pg{major}").
    /// pg_upgrade starts a new database system on timeline 1, which the Barman plugin will not
    /// archive beside the old one, and the old archive stays whole for a recovery to before the
    /// upgrade.</item>
    /// <item>The cluster is Upgrading until the operator reports it healthy; the status check that
    /// runs when the cluster is viewed then moves it to Running.</item>
    /// </list>
    ///
    /// <para>The database is offline while pg_upgrade runs. The images must be built on the same
    /// operating system distribution, which the default tags of one image line are.</para>
    /// </summary>
    public async Task<CnpgCluster> MajorUpgradeAsync(
        Guid tenantId, Guid cnpgClusterId, string targetVersion, bool withoutRecentBackup = false,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        int currentMajor = ExtractMajorVersion(cnpg.PostgresVersion);
        int targetMajor = ExtractMajorVersion(targetVersion);

        if (targetMajor <= currentMajor)
        {
            throw new InvalidOperationException(
                $"Target version ({targetVersion}) must be a higher major version than current ({cnpg.PostgresVersion}).");
        }

        // First the way back. Unless the operator has said to go ahead without one, there must be a
        // completed backup from the last day; nothing has been written yet if there is not.
        if (!withoutRecentBackup)
        {
            await RequireRecentBackupAsync(cnpg, ct);
        }

        // Asked before anything is written, so a cluster that cannot answer stops the upgrade
        // before it starts. The cluster keeps its name throughout, so the answer stays good.
        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);
        bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(client, cnpg.Name, cnpg.Namespace, ct);

        // The manifest carries spec.storage.size; a stale stored size would ask CNPG to shrink.
        await AlignStorageSizeAsync(db, cnpg, client, ct);

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("major-upgrade a Postgres cluster");

        string previousVersion = cnpg.PostgresVersion;
        string? previousArchive = cnpg.ArchiveServerName;
        CnpgClusterStatus previousStatus = cnpg.Status;

        // The same cluster, on the new image, archiving under a new name. Written before the record
        // is saved, so a cluster that refuses it leaves the record as it was.
        cnpg.PostgresVersion = targetVersion;
        cnpg.ArchiveServerName = $"{cnpg.Name}-pg{targetMajor}";
        cnpg.Status = CnpgClusterStatus.Upgrading;

        string? s3SecretName = cnpg.StorageLink is null ? null : $"{cnpg.Name}-s3-credentials";
        string manifest = BuildClusterManifest(cnpg, cnpg.StorageLink, s3SecretName, enginesPodMonitorStands);

        // From here the cluster is being changed, and a change half made is worse than one finished.
        // A caller that goes away now (an API client that times out, a script that is stopped) must
        // not cut the write off, nor leave the record saying the old version while the cluster gets
        // the new one. So the rest runs to its end whether or not anyone is still waiting.
        CancellationToken toTheEnd = CancellationToken.None;

        try
        {
            await client.ApplyManifestAsync(manifest, toTheEnd);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused whole: an apply changes the Cluster or does not. An operator older than 1.26
            // refuses a new major in the image, and that is the likeliest reason.
            cnpg.PostgresVersion = previousVersion;
            cnpg.ArchiveServerName = previousArchive;
            cnpg.Status = previousStatus;
            await db.SaveChangesAsync(CancellationToken.None);

            throw new InvalidOperationException(
                $"The cluster did not accept PostgreSQL {targetVersion}, so {cnpg.Name} still runs {previousVersion} " +
                $"as it did. An in-place major upgrade needs CloudNativePG 1.26 or later. The cluster said: {ex.Message}", ex);
        }

        await db.SaveChangesAsync(toTheEnd);

        return cnpg;
    }

    /// <summary>
    /// Refuses, saying what to do, unless the cluster has a completed backup that finished within
    /// <see cref="MajorUpgradeBackupWindow"/>. A cluster with no bucket has none; backups that cannot
    /// be listed are not known to exist. Each refusal names the way to go ahead without one.
    /// </summary>
    private async Task RequireRecentBackupAsync(CnpgCluster cnpg, CancellationToken ct)
    {
        const string GoAheadAnyway = "or upgrade without a recent backup if the data can be lost.";

        if (cnpg.StorageLink is null)
        {
            throw new InvalidOperationException(
                $"{cnpg.Name} has no backup storage, so there is no backup to go back to if the upgrade fails. " +
                $"Assign an S3 bucket and take a backup first, {GoAheadAnyway}");
        }

        List<CnpgBackup> backups;

        try
        {
            backups = await ListLiveBackupsAsync(cnpg, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The backups of {cnpg.Name} could not be listed, so it is not known whether there is one to go back to: " +
                $"{ex.Message}. Try again, {GoAheadAnyway}", ex);
        }

        DateTime since = DateTime.UtcNow - MajorUpgradeBackupWindow;
        bool recent = backups.Any(b => b.Status == CnpgBackupStatus.Completed && (b.CompletedAt ?? b.StartedAt) >= since);

        if (!recent)
        {
            throw new InvalidOperationException(
                $"{cnpg.Name} has no completed backup from the last 24 hours to go back to if the upgrade fails. " +
                $"Take a backup and upgrade once it has completed, {GoAheadAnyway}");
        }
    }

    // ──────── Backup & Restore ────────

    /// <summary>
    /// Updates the backup schedule, retention window, and max-backup count for an existing
    /// cluster. Saves all three values to the DB then re-applies the ObjectStore (retention)
    /// and ScheduledBackup (schedule) K8s resources so they take effect immediately.
    /// Pass null for schedule to leave it unchanged; pass an empty string to remove it.
    /// </summary>
    public async Task UpdateBackupSettingsAsync(
        Guid tenantId, Guid cnpgClusterId,
        string? schedule, int retentionDays, int maxBackups,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        if (schedule is not null)
            cnpg.BackupSchedule = string.IsNullOrWhiteSpace(schedule) ? null : schedule;

        cnpg.RetentionDays = retentionDays;
        cnpg.MaxBackups = maxBackups;
        await db.SaveChangesAsync(ct);

        if (cnpg.StorageLink is null)
            return;

        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);
        string s3SecretName = $"{cnpg.Name}-s3-credentials";

        // Re-apply ObjectStore so the updated retentionPolicy reaches Barman.
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("update Postgres backup settings");

        await client.ApplyManifestAsync(
            BuildObjectStoreManifest(cnpg.Name, cnpg.Namespace, cnpg.StorageLink, s3SecretName, cnpg.RetentionDays), ct);

        if (!string.IsNullOrWhiteSpace(cnpg.BackupSchedule))
        {
            await client.ApplyManifestAsync(
                BuildScheduledBackupManifest(cnpg.Name, cnpg.Namespace, cnpg.BackupSchedule), ct);
        }
        else
        {
            // Schedule was removed — delete the ScheduledBackup CR if it exists.
            try
            {
                await client.DeleteManifestAsync(
                    "scheduledbackups.postgresql.cnpg.io", $"{cnpg.Name}-scheduled",
                    cnpg.Namespace, ct);
            }
            catch { /* CR may not exist — non-fatal */ }
        }
    }

    /// <summary>
    /// Every backup the cluster has, newest first, as Kubernetes holds them right now. For a caller
    /// that acts on the answer: unlike the detail view's list it is not cut to the newest twenty,
    /// and when the cluster cannot be asked it says so instead of answering with none.
    /// </summary>
    public async Task<List<CnpgBackup>> ListBackupsAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        try
        {
            return await ListLiveBackupsAsync(cnpg, ct);
        }
        catch (Exception unlisted) when (unlisted is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The backups of {cnpg.Name} could not be listed: {unlisted.Message}", unlisted);
        }
    }

    /// <summary>
    /// Deletes completed Backup CRs (and their DB records) that exceed the cluster's
    /// MaxBackups limit. The oldest completed backups are removed first. Running and
    /// failed backups are never deleted. Best-effort — individual failures are logged
    /// to the returned message list rather than thrown.
    /// </summary>
    public async Task<int> CleanupOldBackupsAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        // Fetch the live backup list from K8s so we operate on current state: every backup of the
        // cluster, because the oldest are the ones to go, and not the page's newest twenty. If the
        // list cannot be had we say so: "nothing to clean up" would be a claim about backups nobody saw.
        List<CnpgBackup> liveBackups;

        try
        {
            liveBackups = await ListLiveBackupsAsync(cnpg, ct);
        }
        catch (Exception unlisted) when (unlisted is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The backups of {cnpg.Name} could not be listed, so none were removed: {unlisted.Message}", unlisted);
        }

        int limit = cnpg.MaxBackups > 0 ? cnpg.MaxBackups : 20;

        List<CnpgBackup> completed = liveBackups
            .Where(b => b.Status == CnpgBackupStatus.Completed)
            .OrderByDescending(b => b.StartedAt)
            .ToList();

        if (completed.Count <= limit)
            return 0;

        List<CnpgBackup> toDelete = completed.Skip(limit).ToList();
        int deleted = 0;

        foreach (CnpgBackup backup in toDelete)
        {
            try
            {
                await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).DeleteManifestAsync(
                    "backups.postgresql.cnpg.io", backup.Name,
                    cnpg.Namespace, ct);

                // Also remove from DB if present.
                CnpgBackup? dbRow = await db.CnpgBackups
                    .FirstOrDefaultAsync(b => b.CnpgClusterId == cnpgClusterId && b.Name == backup.Name, ct);
                if (dbRow is not null)
                    db.CnpgBackups.Remove(dbRow);

                deleted++;
            }
            catch { /* Non-fatal — K8s delete may fail if already gone */ }
        }

        if (deleted > 0)
            await db.SaveChangesAsync(ct);

        return deleted;
    }

    /// <summary>
    /// Applies (or re-applies) the ScheduledBackup CR for an existing cluster.
    /// If <paramref name="schedule"/> is provided it is saved to the cluster record
    /// before applying — use this to configure a schedule on a cluster that was
    /// created without one. If omitted, the stored BackupSchedule is used.
    /// Safe to call repeatedly — kubectl apply is idempotent.
    /// </summary>
    public async Task ApplyScheduledBackupAsync(
        Guid tenantId, Guid cnpgClusterId, string? schedule = null, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        if (!string.IsNullOrWhiteSpace(schedule))
        {
            cnpg.BackupSchedule = schedule;
            await db.SaveChangesAsync(ct);
        }

        if (string.IsNullOrWhiteSpace(cnpg.BackupSchedule))
        {
            throw new InvalidOperationException(
                "This cluster has no backup schedule configured.");
        }

        string manifest = BuildScheduledBackupManifest(cnpg.Name, cnpg.Namespace, cnpg.BackupSchedule);

        try
        {
            await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"Failed to apply ScheduledBackup: {ex.Message}");
        }
    }

    /// <summary>
    /// Triggers an on-demand backup of a CNPG cluster. Creates a Backup CR
    /// in Kubernetes that tells Barman to take a base backup to the S3 bucket.
    /// </summary>
    public async Task<CnpgBackup> BackupAsync(Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        if (!cnpg.StorageLinkId.HasValue)
        {
            throw new InvalidOperationException(
                "Backup storage is not configured for this cluster. Assign an S3 bucket first.");
        }

        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);

        // Re-apply the cluster manifest before every on-demand backup. This is a
        // best-effort idempotent reconcile that picks up any config changes (e.g.
        // archive_timeout) without requiring a separate upgrade operation.
        // Ignored on failure — the backup itself is the critical operation.
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("back up a Postgres cluster");

        try
        {
            // Inside the try: when the cluster cannot say, the re-apply is skipped and the backup still runs.
            bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(client, cnpg.Name, cnpg.Namespace, ct);

            await AlignStorageSizeAsync(db, cnpg, client, ct);

            string s3SecretName = $"{cnpg.Name}-s3-credentials";
            await client.ApplyManifestAsync(
                BuildClusterManifest(cnpg, cnpg.StorageLink, s3SecretName, enginesPodMonitorStands), ct);
        }
        catch { /* non-fatal */ }

        // Generate a unique backup name with timestamp.

        string backupName = $"{cnpg.Name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        CnpgBackup backup = new()
        {
            Id = Guid.NewGuid(),
            CnpgClusterId = cnpg.Id,
            Name = backupName,
            Type = CnpgBackupType.OnDemand,
            Status = CnpgBackupStatus.Running
        };

        db.CnpgBackups.Add(backup);
        await db.SaveChangesAsync(ct);

        // Apply the Backup CR to trigger Barman.

        string manifest = BuildBackupManifest(backupName, cnpg.Name, cnpg.Namespace);
        await client.ApplyManifestAsync(manifest, ct);

        return backup;
    }

    /// <summary>
    /// Performs a point-in-time restore into a new CNPG cluster, mirroring the MongoDB
    /// restore pattern: (1) create an empty cluster so it appears in the UI immediately,
    /// (2) transition to Restoring, (3) replace the empty Cluster CR with a recovery CR
    /// that bootstraps from the source cluster's Barman backup up to the target time.
    ///
    /// When <paramref name="backupName"/> is provided the recovery references that specific
    /// CNPG Backup CR directly — simpler and more reliable than using externalClusters.
    /// </summary>
    public async Task<CnpgCluster> RestoreAsync(
        Guid tenantId, Guid sourceCnpgClusterId, string newClusterName,
        DateTime? targetTime = null, string? barmanBackupId = null, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster source = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == sourceCnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Source CNPG cluster not found.");

        if (source.StorageLink is null)
        {
            throw new InvalidOperationException(
                "Source cluster has no backup storage configured. Cannot restore without backups.");
        }

        Clusters.IClusterClient client = await ClusterFor(tenantId, source.KubernetesClusterId, ct);
        bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(client, newClusterName, source.Namespace, ct);

        // The restored cluster is sized from the source, and a stale 50Gi cannot hold 300GB.
        await AlignStorageSizeAsync(db, source, client, ct);

        // Step 1: Persist the new cluster record immediately so it appears in the UI.
        // Skip the empty-cluster-then-delete pattern: CNPG clusters have finalizers, so
        // a delete does not complete instantly. Applying a restore CR against a name that
        // is still being finalized results in an update that CNPG discards, silently
        // leaving the cluster in a broken state. Applying the recovery CR directly on a
        // fresh name is the correct CNPG bootstrap.recovery pattern.

        CnpgCluster restored = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            KubernetesClusterId = source.KubernetesClusterId,
            Name = newClusterName,
            Namespace = source.Namespace,
            PostgresVersion = source.PostgresVersion,
            Instances = source.Instances,
            StorageSize = source.StorageSize,
            StorageLinkId = source.StorageLinkId,
            BackupSchedule = source.BackupSchedule,
            RetentionDays = source.RetentionDays,
            Status = CnpgClusterStatus.Restoring
        };

        db.CnpgClusters.Add(restored);
        await db.SaveChangesAsync(ct);

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("restore a Postgres cluster");

        await client.EnsureNamespaceAsync(source.Namespace, ct);

        // Set up the new cluster's S3 credentials and ObjectStore so they exist
        // before the recovery Cluster CR is applied (CNPG validates the ObjectStore
        // reference at reconcile time).
        string s3SecretName = $"{newClusterName}-s3-credentials";
        await EnsureStorageSecretsInK8sAsync(
            tenantId, source.StorageLink, s3SecretName, source.Namespace, client, ct);
        await client.ApplyManifestAsync(
            BuildObjectStoreManifest(newClusterName, source.Namespace, source.StorageLink, s3SecretName, source.RetentionDays), ct);

        // Ensure the SOURCE cluster's ObjectStore and S3 credentials are present so
        // the recovery externalClusters reference can reach the backup archive.
        string sourceS3SecretName = $"{source.Name}-s3-credentials";
        await EnsureStorageSecretsInK8sAsync(
            tenantId, source.StorageLink, sourceS3SecretName, source.Namespace, client, ct);
        await client.ApplyManifestAsync(
            BuildObjectStoreManifest(source.Name, source.Namespace, source.StorageLink, sourceS3SecretName, source.RetentionDays), ct);

        // Step 2: Apply the recovery Cluster CR directly. CNPG's bootstrap.recovery is
        // only evaluated on initial cluster creation, so this must be applied to a name
        // that has no existing Cluster CR or PVCs in K8s.
        await client.ApplyManifestAsync(
            BuildRestoreManifest(
                restored, source, targetTime, s3SecretName, enginesPodMonitorStands, barmanBackupId: barmanBackupId), ct);

        return restored;
    }

    /// <summary>
    /// Restores a cluster to an earlier moment under its own name, so that every application keeps its
    /// connection string: the Cluster is deleted and recovered from its backups up to
    /// <paramref name="targetTime"/>. The database record is the same one throughout.
    ///
    /// <para>This used to delete the cluster and apply the recovery at once, under the same archive.
    /// The recovery then refused to start ("Expected empty archive": a recovered cluster may not archive
    /// where the backups it came from lie), and the tenant was left with no database at all
    /// (reproduced on kind, see CnpgLiveTests). The way it goes now:</para>
    /// <list type="number">
    /// <item>Before anything is deleted, the moment must have passed and a backup must have finished
    /// before it; otherwise there is nothing to recover to, and nothing is changed.</item>
    /// <item>The Cluster is deleted, and a refusal to delete it is said, not swallowed.</item>
    /// <item>Its pods and volumes go by garbage collection, after the Cluster. The recovery waits for
    /// them, since a recovery under the same name would race them.</item>
    /// <item>The recovery reads the archive the cluster had and writes to a new one,
    /// "{name}-restore-{time}", which <see cref="CnpgCluster.ArchiveServerName"/> then names.</item>
    /// </list>
    ///
    /// <para>Anything that fails after the delete leaves the record Failed and says that the backups
    /// are untouched: restoring again carries on from there.</para>
    /// </summary>
    public async Task<CnpgCluster> RestoreInPlaceAsync(
        Guid tenantId, Guid cnpgClusterId, DateTime targetTime, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        if (cnpg.StorageLink is null)
        {
            throw new InvalidOperationException(
                "Cluster has no backup storage configured. Cannot restore without backups.");
        }

        // First, whether there is anything to recover to. A moment that has not happened yet cannot
        // be reached, and a recovery starts from a backup that finished before the moment.
        DateTime moment = targetTime.ToUniversalTime();

        if (moment > DateTime.UtcNow)
        {
            throw new InvalidOperationException(
                $"{moment:u} is in the future, and a cluster can only be returned to a moment that has passed, " +
                "so nothing was changed.");
        }

        List<CnpgBackup> backups = await ListLiveBackupsAsync(cnpg, ct);

        List<DateTime> finishedBefore = [.. backups
            .Where(b => b.Status == CnpgBackupStatus.Completed && b.CompletedAt is DateTime done && done <= moment)
            .Select(b => WholeSecond(b.CompletedAt!.Value.ToUniversalTime()))];

        if (finishedBefore.Count == 0)
        {
            throw new InvalidOperationException(
                $"{cnpg.Name} has no completed backup that finished before {moment:u}, so there is nothing to " +
                "recover from, and nothing was changed.");
        }

        // Then the moment the recovery is actually given, which is written to the whole second. The
        // cluster reports when a backup finished to the whole second too, while Barman knows it to the
        // fraction: a backup reported as finished at 16:07:55 may have ended at 16:07:55.4, and a
        // recovery to 16:07:55 cannot start from it ("no target backup found"). So when the moment
        // asked for falls in the same second as the backup it needs, the recovery goes to the next
        // second, the first moment that backup can reach. Restoring "to this backup" asks exactly that.
        DateTime asked = WholeSecond(moment);
        DateTime target = finishedBefore.Any(finished => finished.AddSeconds(1) <= asked)
            ? asked
            : finishedBefore.Max().AddSeconds(1);

        // Before the delete too: a cluster deleted for a recovery that cannot be written stays deleted.
        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);
        bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(client, cnpg.Name, cnpg.Namespace, ct);

        // ⚠️ Read the real size BEFORE the delete. Deleting the Cluster resource takes its claims
        // with it, and the recovery recreates them from StorageSize — so a stale value here
        // means restoring 300GB onto 50Gi volumes, and afterwards nothing is left to read.
        await AlignStorageSizeAsync(db, cnpg, client, ct);

        // The cluster as it was, to read the backups from: its archive is the one they lie in.
        CnpgCluster before = new()
        {
            Id = cnpg.Id,
            TenantId = cnpg.TenantId,
            KubernetesClusterId = cnpg.KubernetesClusterId,
            Name = cnpg.Name,
            Namespace = cnpg.Namespace,
            PostgresVersion = cnpg.PostgresVersion,
            StorageSize = cnpg.StorageSize,
            Instances = cnpg.Instances,
            ArchiveServerName = cnpg.ArchiveServerName
        };

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("restore a Postgres cluster in place");

        // Last before the delete, while the cluster still runs: make sure the recovery can find the
        // moment. A recovery to a time stops at the first commit after it; with none in the archive,
        // PostgreSQL ends the recovery as failed, and by then the cluster is gone. A cluster nobody
        // wrote to after the moment has no such commit, so it is given one, and the restore waits
        // until it is archived. Anything that goes wrong here leaves the cluster as it was.
        await MakeTheMomentReachableAsync(client, cnpg, target, ct);

        // The delete is the point of no return. A caller that goes away from here on (an API client
        // that times out while the old volumes go, a script that is stopped) must not leave the
        // cluster deleted with no recovery on its way and the record saying Restoring for ever. So
        // from the delete on, the restore runs to its end whether or not anyone is still waiting.
        CancellationToken toTheEnd = CancellationToken.None;

        // Only the Cluster goes, not the ObjectStore: the recovery reads the backups through it.
        await client.DeleteManifestAsync("clusters.postgresql.cnpg.io", cnpg.Name, cnpg.Namespace, toTheEnd);

        cnpg.Status = CnpgClusterStatus.Restoring;
        await db.SaveChangesAsync(toTheEnd);

        try
        {
            await WaitForTheOldInstancesToGoAsync(client, cnpg, toTheEnd);

            string s3SecretName = $"{cnpg.Name}-s3-credentials";
            await EnsureStorageSecretsInK8sAsync(tenantId, cnpg.StorageLink, s3SecretName, cnpg.Namespace, client, toTheEnd);

            // Re-applied before the Cluster so CNPG finds it at once; it already stands, so this is
            // effectively a no-op update.
            await client.ApplyManifestAsync(
                BuildObjectStoreManifest(cnpg.Name, cnpg.Namespace, cnpg.StorageLink, s3SecretName, cnpg.RetentionDays), toTheEnd);

            // Recovered from the archive it had, written to a new one. "backup-source" is the alias for
            // the archive, because CNPG rejects a bootstrap that names the cluster itself.
            cnpg.ArchiveServerName = $"{cnpg.Name}-restore-{DateTime.UtcNow:yyyyMMddHHmmss}";

            await client.ApplyManifestAsync(
                BuildRestoreManifest(cnpg, before, target, s3SecretName, enginesPodMonitorStands, sourceAlias: "backup-source"),
                toTheEnd);
        }
        catch (Exception ex)
        {
            // Every failure lands here, a cancellation too: nothing the caller does cancels the
            // restore any more, so one that still arrives is a call to the cluster timing out.
            cnpg.ArchiveServerName = before.ArchiveServerName;
            cnpg.Status = CnpgClusterStatus.Failed;
            await db.SaveChangesAsync(CancellationToken.None);

            throw new InvalidOperationException(
                $"{cnpg.Name} was deleted for the restore and could not be recovered: {ex.Message} " +
                "Its backups are untouched in the bucket: Restore again to carry on, once the cause is fixed.", ex);
        }

        await db.SaveChangesAsync(toTheEnd);

        return cnpg;
    }

    /// <summary>
    /// Waits until the deleted cluster's pods and volumes are gone, listing them every
    /// <see cref="InPlaceRestorePoll"/>, and says which are left if they are still there after
    /// <see cref="InPlaceRestoreClearLimit"/>.
    /// </summary>
    private async Task WaitForTheOldInstancesToGoAsync(Clusters.IClusterClient client, CnpgCluster cnpg, CancellationToken ct)
    {
        System.Diagnostics.Stopwatch waited = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            List<string> left = [];

            foreach (string kind in new[] { "persistentvolumeclaims", "pods" })
            {
                string json = await client.GetJsonAsync(kind, cnpg.Namespace, $"cnpg.io/cluster={cnpg.Name}", ct);
                left.AddRange(NamesOfItems(json));
            }

            if (left.Count == 0)
            {
                return;
            }

            if (waited.Elapsed >= InPlaceRestoreClearLimit)
            {
                throw new InvalidOperationException(
                    $"The old cluster's volumes and pods ({string.Join(", ", left.Distinct())}) were still there after " +
                    $"{InPlaceRestoreClearLimit.TotalMinutes:F0} minutes, and a recovery under the same name would race them.");
            }

            await Task.Delay(InPlaceRestorePoll, ct);
        }
    }

    /// <summary>
    /// Commits a transaction on the running cluster once its own clock has passed <paramref name="target"/>,
    /// switches the WAL that holds it out to the archive, and waits until the archiver reports it
    /// archived, listing every <see cref="InPlaceRestorePoll"/> for up to <see cref="InPlaceRestoreArchiveLimit"/>.
    /// Refuses, with nothing changed, when the cluster cannot do it.
    /// </summary>
    private async Task MakeTheMomentReachableAsync(Clusters.IClusterClient client, CnpgCluster cnpg, DateTime target, CancellationToken ct)
    {
        string segment;

        try
        {
            // The commit waits on the cluster's clock, not ours, until the moment has passed: it is
            // the clock the recovery compares against. ON_ERROR_STOP makes a failed statement an
            // error, where psql would otherwise report it on stderr and succeed.
            await client.ExecuteSqlInCnpgDatabaseWithOutputAsync(cnpg.Name, cnpg.Namespace, "postgres", $"""
                \set ON_ERROR_STOP on
                SELECT pg_sleep(GREATEST(0, EXTRACT(EPOCH FROM (TIMESTAMPTZ '{target:yyyy-MM-ddTHH:mm:ssZ}' - clock_timestamp())) + 1)), txid_current();
                """, ChangeIntent.Change, ct);

            // The WAL segment the commit is in, closed now rather than at the next archive_timeout.
            string switched = await client.ExecuteSqlInCnpgDatabaseWithOutputAsync(cnpg.Name, cnpg.Namespace, "postgres", """
                \set ON_ERROR_STOP on
                SELECT pg_walfile_name(pg_switch_wal());
                """, ChangeIntent.Change, ct);

            segment = switched.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"{cnpg.Name} could not commit and archive its latest changes, which a restore over it needs before " +
                $"it is deleted: {ex.Message} So nothing was changed. A restore into a new cluster beside it needs " +
                "nothing from the running cluster.", ex);
        }

        // Archived once the archiver has reached that segment. Names on one timeline sort in order;
        // the first 24 characters are the segment, whatever suffix a backup's history file adds.
        System.Diagnostics.Stopwatch waited = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            string archived = (await client.ExecuteSqlInCnpgDatabaseWithOutputAsync(cnpg.Name, cnpg.Namespace, "postgres",
                "SELECT COALESCE(last_archived_wal, '') FROM pg_stat_archiver;", ChangeIntent.Read, ct)).Trim();

            if (archived.Length >= 24 && segment.Length >= 24 && string.CompareOrdinal(archived[..24], segment[..24]) >= 0)
            {
                return;
            }

            if (waited.Elapsed >= InPlaceRestoreArchiveLimit)
            {
                throw new InvalidOperationException(
                    $"{cnpg.Name}'s latest changes (WAL segment {segment}) were not archived within " +
                    $"{InPlaceRestoreArchiveLimit.TotalMinutes:F0} minutes, so the moment may not be reachable from its " +
                    "backups, and nothing was changed. Check that the cluster's continuous archiving works, then restore again.");
            }

            await Task.Delay(InPlaceRestorePoll, ct);
        }
    }

    /// <summary>A time cut to the whole second, as the cluster reports a backup's and a recovery target is written.</summary>
    private static DateTime WholeSecond(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    /// <summary>The metadata.name of every item in a <c>kubectl get -o json</c> list; none for an empty answer.</summary>
    private static List<string> NamesOfItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("items", out System.Text.Json.JsonElement items))
        {
            return [];
        }

        List<string> names = [];

        foreach (System.Text.Json.JsonElement item in items.EnumerateArray())
        {
            if (item.TryGetProperty("metadata", out System.Text.Json.JsonElement meta)
                && meta.TryGetProperty("name", out System.Text.Json.JsonElement name)
                && name.GetString() is string text)
            {
                names.Add(text);
            }
        }

        return names;
    }

    // ──────── Database Management ────────

    /// <summary>
    /// Creates a new database within a running CNPG cluster. Generates a random
    /// password, runs CREATE ROLE + CREATE DATABASE on the primary, then stores
    /// the connection credentials in the vault tagged for Kubernetes sync.
    /// </summary>
    public async Task<CnpgDatabase> CreateDatabaseAsync(
        Guid tenantId, Guid cnpgClusterId, string databaseName, CancellationToken ct = default)
    {
        // The name is written into SQL that runs as the superuser, and into the Secret that
        // delivers the credentials, so it is held to what both accept before anything else.
        PostgresNames.RequireNewDatabaseName(databaseName);

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        string owner = $"{databaseName}_owner";
        string password = GeneratePassword();

        // Reach the cluster before anything is written. If EntKube has no way to talk to it (no
        // stored kubeconfig, or the cluster is not this tenant's), the request stops here and
        // leaves nothing behind. Writing the record first used to leave a "Creating" database that
        // was never made: listed as if it existed, and, since a cluster's database names are
        // unique, refusing the user's retry with the same name.

        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);

        // Create the database record.

        CnpgDatabase database = new()
        {
            Id = Guid.NewGuid(),
            CnpgClusterId = cnpg.Id,
            Name = databaseName,
            Owner = owner,
            Status = CnpgDatabaseStatus.Creating
        };

        db.CnpgDatabases.Add(database);
        await db.SaveChangesAsync(ct);

        // Execute SQL on the primary to create the role and database.

        string sql = $"""
            CREATE ROLE "{owner}" WITH LOGIN PASSWORD '{password}';
            CREATE DATABASE "{databaseName}" OWNER "{owner}";
            """;

        await client.ExecuteSqlAsync(cnpg.Name, cnpg.Namespace, sql, ChangeIntent.Change, ct);

        // Mark as ready.

        database.Status = CnpgDatabaseStatus.Ready;
        await db.SaveChangesAsync(ct);

        // Store connection credentials in the vault, tagged for K8s sync.
        // The K8s Secret will be named "{cluster}-{database}-credentials" in the
        // cluster's namespace, containing all fields apps need to connect.

        string k8sSecretName = $"{cnpg.Name}-{databaseName}-credentials";
        string host = $"{cnpg.Name}-rw.{cnpg.Namespace}.svc.cluster.local";

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "HOST", host, k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "PORT", "5432", k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "DATABASE", databaseName, k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "USERNAME", owner, k8sSecretName, cnpg.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "PASSWORD", password, k8sSecretName, cnpg.Namespace, ct);

        return database;
    }

    /// <summary>
    /// Deletes a database from a CNPG cluster. Drops the database and role
    /// from PostgreSQL and removes all associated vault secrets.
    /// </summary>
    public async Task DeleteDatabaseAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpg.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        // ⚠️ Checked BEFORE the drop below, whose failures are swallowed: a name that cannot be
        // put into SQL must stop the delete, or the record would go and the database would stay.
        PostgresNames.RequireSafeInSql(database.Name, database.Owner);

        // Drop the database and role from PostgreSQL.
        // If this fails (e.g. database never created, cluster unreachable), we still
        // proceed with removing the record so the user isn't stuck.

        try
        {
            string sql = $"""
                DROP DATABASE IF EXISTS "{database.Name}";
                DROP ROLE IF EXISTS "{database.Owner}";
                """;

            await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlAsync(
                cnpg.Name, cnpg.Namespace, sql, ChangeIntent.Change, ct);
        }
        catch (InvalidOperationException)
        {
            // SQL execution failed — the database may never have been created
            // (e.g. stuck in "Creating" state). Continue with cleanup.
        }

        // Delete the K8s Secret from the cluster's own namespace and from every
        // bound app namespace. Failures are swallowed so a missing or unreachable
        // cluster doesn't block the cleanup.

        string primarySecretName = $"{cnpg.Name}-{database.Name}-credentials";
        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("delete a Postgres database");

        try
        {
            await client.DeleteManifestAsync("Secret", primarySecretName, cnpg.Namespace, ct);
        }
        catch { }

        List<DatabaseBinding> bindings = await db.DatabaseBindings
            .Include(b => b.AppDeployment)
                .ThenInclude(d => d.Cluster)
            .Where(b => b.CnpgDatabaseId == databaseId)
            .ToListAsync(ct);

        foreach (DatabaseBinding binding in bindings)
        {
            try
            {
                // Its own keys, not the Secret — the binding may share the app's own.
                await EntKube.Web.Services.Clusters.SharedSecretKeys.RemoveAsync(
                    await ClusterFor(tenantId, binding.AppDeployment.ClusterId, ct),
                    binding.KubernetesSecretName,
                    binding.AppDeployment.Namespace,
                    EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Database,
                    $"Remove Postgres credentials from '{binding.KubernetesSecretName}'",
                    ct);
            }
            catch { }
        }

        // Remove vault secrets.

        await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);

        // Remove the database record (cascades to DatabaseBinding rows).

        db.CnpgDatabases.Remove(database);
        await db.SaveChangesAsync(ct);
    }

    // ──────── Database Credentials ────────

    /// <summary>
    /// Retrieves the decrypted connection credentials for a database. Returns a
    /// dictionary with keys HOST, PORT, DATABASE, USERNAME, PASSWORD — everything
    /// an application needs to connect. These come from the vault, never stored
    /// in plaintext outside of it.
    /// </summary>
    public async Task<Dictionary<string, string>> GetDatabaseCredentialsAsync(
        Guid tenantId, Guid databaseId, CancellationToken ct = default)
    {
        List<VaultSecret> secrets = await vaultService.GetCnpgDatabaseSecretsAsync(tenantId, databaseId, ct);

        Dictionary<string, string> credentials = new();

        foreach (VaultSecret secret in secrets)
        {
            string? value = await vaultService.GetSecretValueByIdAsync(tenantId, secret.Id, ct);

            if (value is not null)
            {
                credentials[secret.Name] = value;
            }
        }

        return credentials;
    }

    /// <summary>
    /// Pushes the database credentials to Kubernetes as a Secret in the cluster's
    /// namespace. This creates (or updates) a single opaque Secret containing all
    /// connection fields: HOST, PORT, DATABASE, USERNAME, PASSWORD. Applications
    /// can then mount this Secret as env vars or volume to connect to the database.
    /// </summary>
    public async Task SyncDatabaseCredentialsToK8sAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpg.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        Dictionary<string, string> credentials = await GetDatabaseCredentialsAsync(tenantId, databaseId, ct);

        if (credentials.Count == 0)
        {
            throw new InvalidOperationException("No credentials found in the vault for this database.");
        }

        // Sync to the primary namespace (the cluster's own namespace).

        string primarySecretName = $"{cnpg.Name}-{database.Name}-credentials";
        Clusters.IClusterClient primary = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);

        await ApplyCredentialSecretAsync(
            credentials, primarySecretName, cnpg.Namespace, primary, ct);

        // Mark vault secrets as synced so the UI reflects the current state.

        List<VaultSecret> vaultSecrets = await vaultService.GetCnpgDatabaseSecretsAsync(tenantId, databaseId, ct);

        foreach (VaultSecret secret in vaultSecrets)
        {
            await vaultService.ConfigureKubernetesSyncAsync(tenantId, secret.Id, true, primarySecretName, cnpg.Namespace, ct);
        }

        // Propagate to every app deployment bound to this database.

        List<DatabaseBinding> bindings = await db.DatabaseBindings
            .Include(b => b.AppDeployment)
                .ThenInclude(d => d.Cluster)
            .Where(b => b.CnpgDatabaseId == databaseId && b.SyncEnabled)
            .ToListAsync(ct);

        foreach (DatabaseBinding binding in bindings)
        {
            Clusters.IClusterClient client = await ClusterFor(tenantId, binding.AppDeployment.ClusterId, ct);
            string ns = binding.AppDeployment.Namespace;

            await client.EnsureNamespaceAsync(ns, ct);
            await ApplyCredentialSecretAsync(credentials, binding.KubernetesSecretName, ns, client, ct);

            binding.LastSyncedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Writes (or overwrites) a Kubernetes Opaque Secret with the supplied
    /// credential key/value pairs into the given namespace.
    /// </summary>
    /// <summary>
    /// Writes the connection credentials as named keys of a Secret, through
    /// <see cref="EntKube.Web.Services.Clusters.SharedSecretKeys"/> — the binding's Secret may be
    /// the one holding the app's own vault secrets, and an apply would delete those.
    /// </summary>
    private static async Task ApplyCredentialSecretAsync(
        Dictionary<string, string> credentials,
        string secretName, string ns, Clusters.IClusterClient client,
        CancellationToken ct)
        => await EntKube.Web.Services.Clusters.SharedSecretKeys.WriteAsync(
            client, secretName, ns,
            EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Database,
            credentials.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
            $"Sync Postgres credentials into '{secretName}' in {ns}",
            ct);

    // ──────── Password rotation ────────

    /// <summary>
    /// Rotates the password for a database owner role. Generates a new random
    /// password, applies it via ALTER ROLE on the primary, updates the vault,
    /// then syncs credentials to every namespace that holds a copy — the cluster's
    /// own namespace and all bound app deployments.
    /// </summary>
    public async Task RotateDatabasePasswordAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpg.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        PostgresNames.RequireSafeInSql(database.Name, database.Owner);

        string newPassword = GeneratePassword();

        await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlAsync(
            cnpg.Name, cnpg.Namespace,
            $"ALTER ROLE \"{database.Owner}\" PASSWORD '{newPassword}';",
             ChangeIntent.Change, ct);

        string k8sSecretName = $"{cnpg.Name}-{database.Name}-credentials";

        await vaultService.SetCnpgDatabaseSecretAsync(
            tenantId, databaseId, "PASSWORD", newPassword, k8sSecretName, cnpg.Namespace, ct);

        // Re-sync to the cluster namespace and all bound app namespaces.
        await SyncDatabaseCredentialsToK8sAsync(tenantId, cnpgClusterId, databaseId, ct);
    }

    // ──────── Superuser credentials ────────

    /// <summary>
    /// Reads the CNPG-managed <c>&lt;cluster&gt;-superuser</c> Kubernetes Secret and stores
    /// the postgres username and password in vault scoped to the cluster (not a database).
    /// Safe to call repeatedly — upserts the vault entries.
    /// </summary>
    public async Task FetchSuperuserCredentialsAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        string secretName = $"{cnpg.Name}-superuser";
        Clusters.IClusterClient client = await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct);

        string? username = await client.GetSecretValueAsync(secretName, "username", cnpg.Namespace, ct);
        string? password = await client.GetSecretValueAsync(secretName, "password", cnpg.Namespace, ct);

        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(
                $"Could not read the CNPG superuser secret '{secretName}' in namespace '{cnpg.Namespace}'. " +
                "Ensure the cluster is running and the kubeconfig has read access to Secrets.");
        }

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await vaultService.SetCnpgClusterSecretAsync(tenantId, cnpgClusterId, "SUPERUSER_USERNAME", username ?? "postgres", ct);
        await vaultService.SetCnpgClusterSecretAsync(tenantId, cnpgClusterId, "SUPERUSER_PASSWORD", password, ct);
    }

    public async Task<(string? Username, string? Password)> GetSuperuserCredentialsAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        string? username = await vaultService.GetCnpgClusterSecretValueAsync(tenantId, cnpgClusterId, "SUPERUSER_USERNAME", ct);
        string? password = await vaultService.GetCnpgClusterSecretValueAsync(tenantId, cnpgClusterId, "SUPERUSER_PASSWORD", ct);
        return (username, password);
    }

    /// <summary>
    /// Returns true when all tables in the public schema are already owned by the
    /// database's configured owner — i.e. no ownership fix is needed.
    /// </summary>
    public async Task<bool> IsDatabaseOwnershipCorrectAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpgClusterId, ct)
            ?? throw new InvalidOperationException("Database not found.");

        PostgresNames.RequireSafeInSql(database.Name, database.Owner);

        string sql = $"""
            SELECT CASE WHEN COUNT(*) = 0 THEN 'ok' ELSE 'fix' END
            FROM pg_tables
            WHERE schemaname = 'public'
              AND tableowner != '{database.Owner}';
            """;

        string result = await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlInCnpgDatabaseWithOutputAsync(
            cnpg.Name, cnpg.Namespace, database.Name, sql,
             ChangeIntent.Read, ct);

        return result.Trim() == "ok";
    }

    /// <summary>
    /// The golang-migrate state an application has left in a database: the schema version it last
    /// reached, and whether that migration is half-applied.
    ///
    /// <para>Returns null when the database carries no such state at all — either it is empty, or whatever
    /// lives in it does not use golang-migrate. That is not an error and must not read as one: an empty
    /// database is the normal case for a fresh install, and the query failing is how Postgres reports a
    /// missing table.</para>
    ///
    /// <para>Worth reading before an install because a schema only ever moves forward. An application
    /// handed a database written by a newer version of itself does not fail at connect time, where it
    /// would be obvious — it connects, migrates, and dies on the migration, minutes into a Helm wait that
    /// then reports nothing but a lapsed deadline.</para>
    /// </summary>
    public async Task<(int Version, bool Dirty)?> ReadMigrateSchemaVersionAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster? cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct);

        CnpgDatabase? database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpgClusterId, ct);

        if (cnpg is null || database is null) return null;

        // A name that cannot be put into SQL is one more way of not knowing — the same answer as
        // an unreachable cluster, so an install this only advises is not stopped by it.
        if (PostgresNames.WhyNotSafeInSql(database.Name) is not null) return null;

        Clusters.IClusterClient? reachable =
            await clusters.ForAsync(cnpg.TenantId, cnpg.KubernetesClusterId, ct);

        if (reachable is null) return null;

        const string sql = "SELECT version || '|' || dirty FROM schema_migrations LIMIT 1;";

        string output;
        try
        {
            output = await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlInCnpgDatabaseWithOutputAsync(
                cnpg.Name, cnpg.Namespace, database.Name, sql, ChangeIntent.Read, ct);
        }
        catch (Exception)
        {
            // No schema_migrations table, or the cluster is not reachable right now. Both mean "nothing
            // known", and neither is a reason to stand in the way of an install.
            return null;
        }

        return ParseMigrateSchemaVersion(output);
    }

    /// <summary>
    /// Reads <c>version|dirty</c> out of psql's tuples-only output. Null for anything else, including the
    /// empty result a table with no rows produces.
    /// </summary>
    public static (int Version, bool Dirty)? ParseMigrateSchemaVersion(string? psqlOutput)
    {
        string line = (psqlOutput ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains('|')) ?? "";

        string[] parts = line.Split('|');

        if (parts.Length != 2 || !int.TryParse(parts[0].Trim(), out int version)) return null;

        string flag = parts[1].Trim();
        bool dirty = flag is "t" or "true" or "T" or "True";

        return (version, dirty);
    }

    /// <summary>
    /// Grants full ownership of all objects in the public schema to the database owner.
    /// Runs as the <c>postgres</c> superuser via <c>kubectl exec</c> (peer auth —
    /// no password needed). Use this to fix permission errors after restoring a
    /// database dump from another Keycloak or application instance.
    /// </summary>
    public async Task GrantDatabaseOwnerPermissionsAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpgClusterId, ct)
            ?? throw new InvalidOperationException("Database not found.");

        PostgresNames.RequireSafeInSql(database.Name, database.Owner);

        // Grant all schema-level permissions, reassign default privileges, and transfer
        // ownership of existing objects so Liquibase DDL operations succeed.
        // Running as 'postgres' superuser via kubectl exec peer auth — no password needed.
        string sql = $"""
            GRANT ALL PRIVILEGES ON ALL TABLES IN SCHEMA public TO "{database.Owner}";
            GRANT ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public TO "{database.Owner}";
            GRANT ALL PRIVILEGES ON ALL FUNCTIONS IN SCHEMA public TO "{database.Owner}";
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT ALL ON TABLES TO "{database.Owner}";
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT ALL ON SEQUENCES TO "{database.Owner}";
            DO $$
            DECLARE r RECORD;
            BEGIN
                FOR r IN SELECT tablename FROM pg_tables WHERE schemaname = 'public' LOOP
                    EXECUTE format('ALTER TABLE public.%I OWNER TO "{database.Owner}"', r.tablename);
                END LOOP;
                FOR r IN SELECT sequence_name FROM information_schema.sequences WHERE sequence_schema = 'public' LOOP
                    EXECUTE format('ALTER SEQUENCE public.%I OWNER TO "{database.Owner}"', r.sequence_name);
                END LOOP;
                FOR r IN SELECT table_name FROM information_schema.views WHERE table_schema = 'public' LOOP
                    EXECUTE format('ALTER VIEW public.%I OWNER TO "{database.Owner}"', r.table_name);
                END LOOP;
            END $$;
            """;

        await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlInCnpgDatabaseAsync(
            cnpg.Name, cnpg.Namespace, database.Name, sql,
             ChangeIntent.Change, ct);
    }

    public async Task ReleaseLiquibaseLockAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpgClusterId, ct)
            ?? throw new InvalidOperationException("Database not found.");

        PostgresNames.RequireSafeInSql(database.Name);

        const string sql = """
            UPDATE databasechangeloglock
               SET locked = false, lockgranted = null, lockedby = null
             WHERE id = 1;
            """;

        await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlInCnpgDatabaseAsync(
            cnpg.Name, cnpg.Namespace, database.Name, sql,
             ChangeIntent.Change, ct);
    }

    public async Task FixKeycloakRealmFrontendUrlAsync(
        Guid tenantId, Guid cnpgClusterId, Guid databaseId, string frontendUrl,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster cnpg = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("CNPG cluster not found.");

        CnpgDatabase database = await db.CnpgDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgClusterId == cnpgClusterId, ct)
            ?? throw new InvalidOperationException("Database not found.");

        // The URL is written between single quotes below, and the database name into psql's
        // arguments; both are refused unless they cannot leave their quotes.
        PostgresNames.RequireSafeInSql(database.Name);

        if (WhyNotAPlainUrl(frontendUrl) is { } why)
        {
            throw new InvalidOperationException(why);
        }

        // Replace frontendUrl for every realm (delete+insert avoids relying on constraint names).
        // Also reset the rootUrl of built-in clients to Keycloak's ${authBaseUrl} placeholder so
        // the admin/account consoles derive their base URL from the running server rather than the
        // old hostname that was baked in by the restored database.
        string sql = $$"""
            DELETE FROM realm_attribute WHERE name = 'frontendUrl';
            INSERT INTO realm_attribute (realm_id, name, value)
            SELECT id, 'frontendUrl', '{{frontendUrl}}' FROM realm;

            UPDATE keycloak_client
               SET root_url = '${authBaseUrl}'
             WHERE client_id IN ('security-admin-console', 'account', 'account-console', 'broker');
            """;

        await (await ClusterFor(tenantId, cnpg.KubernetesClusterId, ct)).ExecuteSqlInCnpgDatabaseAsync(
            cnpg.Name, cnpg.Namespace, database.Name, sql,
             ChangeIntent.Change, ct);
    }

    /// <summary>
    /// Why <paramref name="url"/> cannot be written into Keycloak's realm table as its front-end
    /// URL, or null when it can. It has to be an address a browser would open — absolute, http or
    /// https — and it is written between single quotes, so a quote, a backslash or a control
    /// character is refused even where a URL could carry one.
    /// </summary>
    private static string? WhyNotAPlainUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            return $"'{url}' is not an http or https address.";
        }

        if (url!.Any(c => c is '\'' or '\\' || char.IsControl(c)))
        {
            return $"'{url}' contains a quote, a backslash or a control character, so EntKube will not write it into SQL.";
        }

        return null;
    }

    // ──────── DatabaseBinding management ────────

    /// <summary>
    /// Returns all database bindings for a specific app deployment, with their
    /// CNPG and MongoDB database navigation properties populated.
    /// </summary>
    public async Task<List<DatabaseBinding>> GetDatabaseBindingsAsync(
        Guid tenantId, Guid appDeploymentId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.DatabaseBindings
            .Include(b => b.CnpgDatabase)
                .ThenInclude(d => d!.CnpgCluster)
            .Include(b => b.MongoDatabase)
                .ThenInclude(d => d!.MongoCluster)
            .Include(b => b.RegisteredPostgresDatabase)
            // DatabaseBinding carries no TenantId of its own, so the scope travels through the
            // deployment it belongs to.
            .Where(b => b.AppDeploymentId == appDeploymentId
                     && b.AppDeployment.App.Customer.TenantId == tenantId)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Creates a binding between a CNPG database and an app deployment. Does not
    /// sync immediately — call SyncDatabaseCredentialsToK8sAsync to push credentials.
    /// </summary>
    /// <param name="tenantId">
    /// Whose deployment and whose database — <b>both</b> are checked. A binding is a pairing, so
    /// scoping one end still lets the other cross: unscoped this wrote a row joining any
    /// deployment to any database, and the binding is what syncs the database credentials into
    /// the application's namespace.
    ///
    /// <para>⚠️ It wrote with <em>no</em> validation at all — not even that either id existed —
    /// so there was no lookup here to be missing a predicate. The sibling services
    /// (Redis, RabbitMQ, Elasticsearch, Kafka) already take a <c>tenantId</c> and stamp it on the
    /// row; <c>DatabaseBinding</c> and <c>StorageBinding</c> have no tenant column, which is
    /// likely why nobody added the parameter to these. The schema shape predicted the gap.</para>
    /// </param>
    public async Task<DatabaseBinding> AddCnpgDatabaseBindingAsync(
        Guid tenantId, Guid appDeploymentId, Guid cnpgDatabaseId, string kubernetesSecretName,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        bool databaseIsTenants = await db.CnpgDatabases
            .AnyAsync(d => d.Id == cnpgDatabaseId && d.CnpgCluster.TenantId == tenantId, ct);

        if (!databaseIsTenants)
        {
            throw new InvalidOperationException(
                "Database not found, or it does not belong to this tenant.");
        }

        // The deployment is Delivery's, so it is asked of Delivery — which is also how the
        // sibling services reach deployments since the module contexts landed.
        if (await delivery.GetDeploymentAsync(tenantId, appDeploymentId, ct) is null)
        {
            throw new InvalidOperationException(
                "Deployment not found, or it does not belong to this tenant.");
        }

        DatabaseBinding binding = new()
        {
            Id = Guid.NewGuid(),
            AppDeploymentId = appDeploymentId,
            CnpgDatabaseId = cnpgDatabaseId,
            KubernetesSecretName = kubernetesSecretName
        };

        db.DatabaseBindings.Add(binding);
        await db.SaveChangesAsync(ct);
        return binding;
    }

    /// <summary>
    /// Removes a database binding. Does not delete the Kubernetes Secret from the
    /// app's namespace — that must be cleaned up manually if desired.
    /// </summary>
    public async Task RemoveDatabaseBindingAsync(
        Guid tenantId, Guid bindingId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        DatabaseBinding binding = await db.DatabaseBindings
            .FirstOrDefaultAsync(
                b => b.Id == bindingId && b.AppDeployment.App.Customer.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException(
                "Binding not found, or it does not belong to this tenant.");

        db.DatabaseBindings.Remove(binding);
        await db.SaveChangesAsync(ct);
    }

    // ──────── Queries ────────

    /// <summary>
    /// Gets all managed CNPG clusters for a tenant, including their databases.
    /// </summary>
    public async Task<List<CnpgCluster>> GetClustersAsync(Guid tenantId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .ThenInclude(k => k.Environment)
            .Include(c => c.StorageLink)
            .Include(c => c.Databases)
            .Include(c => c.Backups.OrderByDescending(b => b.StartedAt).Take(5))
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Gets a single managed CNPG cluster by ID.
    /// </summary>
    public async Task<CnpgCluster?> GetClusterAsync(Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .ThenInclude(k => k.Environment)
            .Include(c => c.StorageLink)
            .Include(c => c.Databases)
            .Include(c => c.Backups.OrderByDescending(b => b.StartedAt).Take(10))
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>
    /// Gets the full detail for a CNPG cluster including live pod status from K8s.
    /// Queries the Cluster CRD status for phase/primary info and lists pods to
    /// show which is primary vs replica, their readiness, and replication lag.
    /// </summary>
    public async Task<CnpgClusterDetail?> GetClusterDetailAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster? cluster = await db.CnpgClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .Include(c => c.Databases)
            .Include(c => c.Backups.OrderByDescending(b => b.StartedAt).Take(20))
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return null;
        }

        CnpgClusterDetail detail = new()
        {
            Cluster = cluster,
            Phase = "Querying...",
            Backups = cluster.Backups.OrderByDescending(b => b.StartedAt).ToList()
        };

        try
        {
            // Query the CNPG Cluster CRD status for phase and primary info.

            Clusters.IClusterClient client = await ClusterFor(tenantId, cluster.KubernetesClusterId, ct);

            string clusterJson = await client.GetJsonAsync(
                $"cluster.postgresql.cnpg.io/{cluster.Name}",
                cluster.Namespace, ct: ct);

            ParseClusterStatus(clusterJson, detail);

            // The page shows what the cluster has, not what EntKube recorded at create time —
            // and the stored size is corrected here, before the drift check below builds a
            // manifest from it. This writes EntKube's own record only, never the cluster, so
            // it raises no acknowledgment (see the note on drift below).
            try
            {
                detail.Storage = await AlignStorageSizeAsync(db, cluster, client, ct, clusterJson);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failed save must not cost the operator the rest of the panel.
            }

            // Query pods belonging to this CNPG cluster via label selector.

            string podsJson = await (await ClusterFor(tenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
                "pods", cluster.Namespace,
                $"cnpg.io/cluster={cluster.Name}", ct);

            detail.Pods = ParsePodList(podsJson, detail.CurrentPrimary);

            // Reconcile the persisted status with the live K8s state.
            // If the cluster reports healthy but we still say "Creating", update it.

            await ReconcileClusterStatusAsync(cluster, detail, ct);

            // ⚠️ This used to APPLY the generated manifest here, fire-and-forget, so that a
            // configuration change shipped in a new release (archive_timeout, target:primary on
            // the ScheduledBackup) reached the cluster the next time somebody opened the panel.
            // Three things were wrong with it, and the comment that stood here asserted the
            // opposite of the first:
            //
            //   * "kubectl apply is idempotent — a cheap no-op GET with no write" is not what
            //     the gate sees. The gate asks before every apply, whatever the apply would do,
            //     so EXPANDING A POSTGRES CLUSTER RAISED AN ACKNOWLEDGMENT DIALOG. A read must
            //     never ask: an operator cannot tell a prompt they caused from one they did not.
            //   * It was not even a no-op. kubectl rewrites last-applied-configuration, and the
            //     reported diff was exactly that annotation and nothing else.
            //   * `_ =` meant the write outlived the request that started it, raced with the
            //     render, and reported its failures to nobody.
            //
            // Detected instead, by server-side dry run — which writes nothing and asks nothing.
            // Re-applying is ReapplyClusterManifestsAsync, an action with one dialog, taken by an
            // operator who can see what it would change.
            await DetectManifestDriftAsync(cluster, detail, ct);

            // Query K8s Backup CRs and populate detail.Backups directly so the UI always
            // reflects live state. DB persistence is a separate best-effort step below.

            detail.Backups = await FetchBackupsFromK8sAsync(cluster, ct);
        }
        catch (Exception)
        {
            // If K8s is unreachable, we still return the DB record with empty pod info.
            detail.Phase = "Unable to reach cluster";
        }

        // Persist any newly discovered backups to the DB (for restore source selection etc.).
        // This is best-effort — a failure here never prevents backups from being displayed,
        // since detail.Backups is already populated from K8s above.

        await PersistK8sBackupsAsync(cluster.Id, detail.Backups, ct);

        // If K8s was unreachable, fall back to whatever is already in the DB.

        if (detail.Backups.Count == 0)
        {
            using DataServicesDbContext backupsDb = dbFactory.CreateDbContext();
            detail.Backups = await backupsDb.CnpgBackups
                .Where(b => b.CnpgClusterId == cluster.Id)
                .OrderByDescending(b => b.StartedAt)
                .Take(20)
                .ToListAsync(ct);
        }

        return detail;
    }

    /// <summary>
    /// Re-applies the CNPG Cluster and ScheduledBackup manifests to K8s so that
    /// any code-level config changes (e.g. archive_timeout, target:primary) reach
    /// existing clusters without requiring a manual upgrade. kubectl apply is
    /// idempotent — when the spec is already in sync it issues no write. Errors
    /// are swallowed because this is a best-effort background reconcile.
    /// </summary>
    /// <summary>
    /// Asks the cluster how it differs from the manifest EntKube would generate, and records the
    /// answer on the detail. Writes nothing, so it raises no acknowledgment.
    ///
    /// <para>Three outcomes, not two: "could not tell" is kept distinct from "no difference",
    /// because collapsing them reports a drifted cluster as healthy the moment the cluster stops
    /// answering — which is when an operator most wants to know.</para>
    /// </summary>
    private async Task DetectManifestDriftAsync(
        CnpgCluster cluster, CnpgClusterDetail detail, CancellationToken ct)
    {
        if (cluster.StorageLink is null)
        {
            return;
        }

        try
        {
            Clusters.IClusterClient client =
                await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);

            // The question the re-apply asks, of the same cluster and the same name, or the banner reports a
            // difference the re-apply would not make (and invites it). Unanswerable is Unknown, below.
            bool enginesPodMonitorStands =
                await EnginesPodMonitorStandsAsync(client, cluster.Name, cluster.Namespace, ct);

            Clusters.ManifestDiff diff = await client.DiffManifestAsync(
                BuildClusterManifest(
                    cluster, cluster.StorageLink, $"{cluster.Name}-s3-credentials", enginesPodMonitorStands),
                cluster.Namespace, ct);

            detail.ConfigurationDrift = diff.Outcome;
            detail.ConfigurationDriftText = diff.Text;
        }
        catch
        {
            detail.ConfigurationDrift = Clusters.DiffOutcome.Unknown;
        }
    }

    /// <summary>
    /// Applies the manifest EntKube would generate for this cluster — the Cluster CR and, when
    /// one is configured, the ScheduledBackup. This is what the detail panel's "re-apply" offers
    /// once <see cref="CnpgClusterDetail.ConfigurationDrift"/> says the live object differs.
    ///
    /// <para>One action, one acknowledgment: the two applies are one decision, and the operator
    /// has already seen the diff that prompted it.</para>
    /// </summary>
    public async Task<KubernetesOperationResult<string>> ReapplyClusterManifestsAsync(
        Guid tenantId, Guid cnpgClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        CnpgCluster? cluster = await db.CnpgClusters
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == cnpgClusterId && c.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return KubernetesOperationResult<string>.Failure("Cluster not found, or not this tenant's.");
        }

        if (cluster.StorageLink is null)
        {
            return KubernetesOperationResult<string>.Failure(
                "This cluster has no storage link, so there is no manifest to apply.");
        }

        using IDisposable operation = gate.BeginOperation(
            $"re-apply the configuration of {cluster.Name} in {cluster.Namespace}");

        try
        {
            Clusters.IClusterClient client =
                await ClusterFor(tenantId, cluster.KubernetesClusterId, ct);
            // The drift check's question, asked the same way (see DetectManifestDriftAsync).
            bool enginesPodMonitorStands = await EnginesPodMonitorStandsAsync(client, cluster.Name, cluster.Namespace, ct);

            await AlignStorageSizeAsync(db, cluster, client, ct);

            string output = await client.ApplyManifestAsync(
                BuildClusterManifest(
                    cluster, cluster.StorageLink, $"{cluster.Name}-s3-credentials", enginesPodMonitorStands), ct);

            if (!string.IsNullOrWhiteSpace(cluster.BackupSchedule))
            {
                await client.ApplyManifestAsync(
                    BuildScheduledBackupManifest(
                        cluster.Name, cluster.Namespace, cluster.BackupSchedule), ct);
            }

            return KubernetesOperationResult<string>.Success(output);
        }
        catch (Exception ex)
        {
            return KubernetesOperationResult<string>.Failure(ex.Message);
        }
    }

    /// <summary>
    /// Reconciles the persisted cluster status with the live Kubernetes state.
    /// Transitions from Creating/Restoring to Running when the cluster becomes healthy,
    /// and marks Failed if the cluster phase indicates an error condition.
    /// </summary>
    private async Task ReconcileClusterStatusAsync(
        CnpgCluster cluster, CnpgClusterDetail detail, CancellationToken ct)
    {
        CnpgClusterStatus? newStatus = DetermineStatusFromPhase(detail.Phase, cluster.Status);

        if (newStatus is null || newStatus == cluster.Status)
        {
            return;
        }

        try
        {
            using DataServicesDbContext db = dbFactory.CreateDbContext();
            CnpgCluster? tracked = await db.CnpgClusters.FindAsync([cluster.Id], ct);

            if (tracked is not null && tracked.Status != newStatus.Value)
            {
                tracked.Status = newStatus.Value;
                await db.SaveChangesAsync(ct);
                cluster.Status = newStatus.Value;
            }
        }
        catch
        {
            // Non-fatal: status reconciliation failure should not prevent the detail view loading.
        }
    }

    /// <summary>
    /// Maps the live CNPG cluster phase string to the appropriate managed status.
    /// Returns null if no transition should occur.
    /// </summary>
    /// <summary>
    /// Queries K8s for all Backup CRs in the cluster's namespace and returns them as
    /// in-memory CnpgBackup objects (not yet persisted). This is the display-time source
    /// of truth — the UI always shows what K8s has, regardless of DB state.
    /// Returns an empty list if the query fails (K8s unreachable, CRD missing, etc.), and at most
    /// the 20 newest: a list to look at, not to act on. Cleanup uses <see cref="ListLiveBackupsAsync"/>.
    /// </summary>
    private async Task<List<CnpgBackup>> FetchBackupsFromK8sAsync(
        CnpgCluster cluster, CancellationToken ct)
    {
        try
        {
            return [.. (await ListLiveBackupsAsync(cluster, ct)).Take(20)];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Every Backup resource of the cluster, newest first, as Kubernetes has them right now. Unlike
    /// the display list above it is neither cut short nor quiet: a cluster that cannot be asked
    /// throws, so a caller about to act on the list never mistakes "could not look" for "none".
    /// </summary>
    private async Task<List<CnpgBackup>> ListLiveBackupsAsync(CnpgCluster cluster, CancellationToken ct)
    {
        // Query all Backup CRs in the namespace without a label selector so we are
        // not sensitive to label differences across CNPG versions or plugin configurations.
        string backupsJson = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "backups.postgresql.cnpg.io",
            cluster.Namespace,
            ct: ct);

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(backupsJson);
        System.Text.Json.JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("items", out System.Text.Json.JsonElement items))
            return [];

        List<CnpgBackup> result = [];

        foreach (System.Text.Json.JsonElement item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("metadata", out System.Text.Json.JsonElement meta))
                continue;

            string? name = meta.TryGetProperty("name", out System.Text.Json.JsonElement nameEl)
                ? nameEl.GetString() : null;
            if (string.IsNullOrEmpty(name))
                continue;

            // Filter to backups belonging to this cluster via spec.cluster.name.
            if (!item.TryGetProperty("spec", out System.Text.Json.JsonElement spec)
                || !spec.TryGetProperty("cluster", out System.Text.Json.JsonElement clusterEl)
                || !clusterEl.TryGetProperty("name", out System.Text.Json.JsonElement clusterNameEl)
                || clusterNameEl.GetString() != cluster.Name)
                continue;

            string phase = "";
            string? barmanId = null;
            DateTime? startedAt = null;
            DateTime? stoppedAt = null;

            if (item.TryGetProperty("status", out System.Text.Json.JsonElement status))
            {
                if (status.TryGetProperty("phase", out System.Text.Json.JsonElement phaseEl))
                    phase = phaseEl.GetString() ?? "";

                if (status.TryGetProperty("backupId", out System.Text.Json.JsonElement barmanIdEl))
                    barmanId = barmanIdEl.GetString();

                if (status.TryGetProperty("startedAt", out System.Text.Json.JsonElement startEl)
                    && DateTime.TryParse(startEl.GetString(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsedStart))
                    startedAt = parsedStart;

                if (status.TryGetProperty("stoppedAt", out System.Text.Json.JsonElement stopEl)
                    && DateTime.TryParse(stopEl.GetString(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsedStop))
                    stoppedAt = parsedStop;
            }

            CnpgBackupStatus backupStatus = phase.ToLowerInvariant() switch
            {
                "completed" => CnpgBackupStatus.Completed,
                "failed" => CnpgBackupStatus.Failed,
                _ => CnpgBackupStatus.Running
            };

            // A backup not created by our BackupAsync is from the ScheduledBackup CR.
            CnpgBackupType backupType = name.StartsWith($"{cluster.Name}-")
                && name.Length > cluster.Name.Length + 1
                && !meta.TryGetProperty("ownerReferences", out _)
                ? CnpgBackupType.OnDemand
                : CnpgBackupType.Scheduled;

            result.Add(new CnpgBackup
            {
                Id = Guid.Empty,
                CnpgClusterId = cluster.Id,
                Name = name,
                Type = backupType,
                Status = backupStatus,
                StartedAt = startedAt ?? DateTime.UtcNow,
                CompletedAt = backupStatus != CnpgBackupStatus.Running ? stoppedAt : null,
                BarmanId = barmanId
            });
        }

        return [.. result.OrderByDescending(b => b.StartedAt)];
    }

    /// <summary>
    /// Persists backups fetched from K8s into the CnpgBackup table. Inserts rows that
    /// are not yet in the DB and updates the status of any rows that have changed.
    /// Best-effort — exceptions are swallowed so a DB failure never breaks the detail view.
    /// </summary>
    private async Task PersistK8sBackupsAsync(
        Guid cnpgClusterId, List<CnpgBackup> k8sBackups, CancellationToken ct)
    {
        if (k8sBackups.Count == 0)
            return;

        // Each backup is saved in its own context so a unique-constraint violation on one
        // row (e.g. from a concurrent request) does not roll back saves for other rows.
        foreach (CnpgBackup k8s in k8sBackups)
        {
            try
            {
                using DataServicesDbContext db = dbFactory.CreateDbContext();

                CnpgBackup? existing = await db.CnpgBackups
                    .FirstOrDefaultAsync(
                        b => b.CnpgClusterId == cnpgClusterId && b.Name == k8s.Name, ct);

                if (existing is null)
                {
                    db.CnpgBackups.Add(new CnpgBackup
                    {
                        Id = Guid.NewGuid(),
                        CnpgClusterId = cnpgClusterId,
                        Name = k8s.Name,
                        Type = k8s.Type,
                        Status = k8s.Status,
                        StartedAt = k8s.StartedAt,
                        CompletedAt = k8s.CompletedAt
                    });
                    await db.SaveChangesAsync(ct);
                }
                else if (existing.Status != k8s.Status)
                {
                    existing.Status = k8s.Status;
                    if (k8s.Status != CnpgBackupStatus.Running)
                        existing.CompletedAt = k8s.CompletedAt ?? DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch
            {
                // DB persistence is optional — the backup list is already set from K8s.
            }
        }
    }

    private static CnpgClusterStatus? DetermineStatusFromPhase(string phase, CnpgClusterStatus currentStatus)
    {
        string lower = phase.ToLowerInvariant();

        // Healthy / running phases — cluster is ready.

        if (lower.Contains("healthy") || lower == "cluster in healthy state")
        {
            if (currentStatus is CnpgClusterStatus.Creating
                or CnpgClusterStatus.Restoring
                or CnpgClusterStatus.Upgrading
                or CnpgClusterStatus.Failed)
            {
                return CnpgClusterStatus.Running;
            }
        }

        // Failure phases.

        if (lower.Contains("failed") || lower.Contains("error"))
        {
            if (currentStatus is not CnpgClusterStatus.Failed and not CnpgClusterStatus.Deleting)
            {
                return CnpgClusterStatus.Failed;
            }
        }

        return null;
    }

    // ──────── Private Helpers ────────

    /// <summary>
    /// Ensures the S3 storage credentials are available as a Kubernetes Secret
    /// in the target namespace so CNPG's Barman can access the backup bucket.
    /// </summary>
    private async Task EnsureStorageSecretsInK8sAsync(
        Guid tenantId, StorageLink storageLink, string secretName, string ns,
        Clusters.IClusterClient client, CancellationToken ct)
    {
        // Retrieve the S3 credentials from the vault and physically create a
        // Kubernetes Secret in the target namespace. The CNPG ObjectStore references
        // this Secret to authenticate with the S3-compatible storage.

        List<VaultSecret> secrets = await vaultService.GetStorageLinkSecretsAsync(tenantId, storageLink.Id, ct);

        foreach (VaultSecret secret in secrets)
        {
            if (secret.Name == "ACCESS_KEY" || secret.Name == "SECRET_KEY")
            {
                await vaultService.ConfigureKubernetesSyncAsync(tenantId, secret.Id, true, secretName, ns, ct);
            }
        }

        // Decrypt the actual credential values so we can create the K8s Secret immediately.

        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, storageLink.Id, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, storageLink.Id, "SECRET_KEY", ct);

        if (accessKey is null || secretKey is null)
        {
            throw new InvalidOperationException(
                "S3 credentials (ACCESS_KEY and SECRET_KEY) are missing from the storage link vault. " +
                "Add them via the Storage tab before creating a backup-enabled cluster.");
        }

        // Apply the Secret manifest directly so it exists immediately for the ObjectStore.

        string accessKeyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(accessKey));
        string secretKeyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secretKey));

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: Secret");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {secretName}");
        sb.AppendLine($"  namespace: {ns}");
        // Mark as EntKube-managed so the deployment importer won't re-adopt it.
        sb.AppendLine("  labels:");
        sb.AppendLine($"    {VaultService.ManagedByLabelKey}: {VaultService.ManagedByLabelValue}");
        sb.AppendLine("    entkube.io/managed: \"true\"");
        sb.AppendLine("type: Opaque");
        sb.AppendLine("data:");
        sb.AppendLine($"  ACCESS_KEY: {accessKeyB64}");
        sb.AppendLine($"  SECRET_KEY: {secretKeyB64}");

        await client.ApplyManifestAsync(sb.ToString(), ct);
    }

    /// <summary>
    /// Stores a single database credential in the vault with K8s sync configuration.
    /// </summary>
    private async Task StoreDatabaseSecretAsync(
        Guid tenantId, Guid databaseId, string name, string value,
        string k8sSecretName, string k8sNamespace, CancellationToken ct)
    {
        await vaultService.SetCnpgDatabaseSecretAsync(
            tenantId, databaseId, name, value, k8sSecretName, k8sNamespace, ct);
    }

    /// <summary>
    /// Removes all vault secrets associated with a CNPG database.
    ///
    /// <para>Delegated to <c>VaultService</c>, which owns that table. This read it directly and
    /// filtered on <c>CnpgDatabaseId</c> alone — with a <c>tenantId</c> in scope that it never
    /// used — so a database id from another tenant deleted that tenant's secrets.</para>
    /// </summary>
    private async Task DeleteDatabaseSecretsAsync(Guid tenantId, Guid databaseId, CancellationToken ct)
        => await vaultService.DeleteCnpgDatabaseSecretsAsync(tenantId, databaseId, ct);

    /// <summary>
    /// Generates a secure random password for database roles.
    /// </summary>
    private static string GeneratePassword()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes).Replace("+", "x").Replace("/", "y")[..32];
    }

    // ──────── Manifest Builders ────────

    /// <summary>
    /// Extracts the major version number from a PostgreSQL version string.
    /// Handles formats like "18", "18.1", "16.4-1" etc.
    /// </summary>
    private static int ExtractMajorVersion(string version)
    {
        string majorPart = version.Split('.')[0].Split('-')[0];
        return int.Parse(majorPart);
    }

    /// <summary>
    /// Builds the CNPG Cluster CRD manifest. Includes Barman backup configuration
    /// if a storage link is configured.
    /// </summary>
    /// <param name="enginesPodMonitorStands">
    /// <see cref="EnginesPodMonitorStandsAsync"/>'s answer, read by the caller so this stays a pure function
    /// of its inputs: the drift check diffs against it, and must see what the re-apply would write.
    /// </param>
    private static string BuildClusterManifest(
        CnpgCluster cnpg, StorageLink? storageLink, string? s3SecretName, bool enginesPodMonitorStands)
    {
        StringBuilder sb = new();

        sb.AppendLine("apiVersion: postgresql.cnpg.io/v1");
        sb.AppendLine("kind: Cluster");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {cnpg.Name}");
        sb.AppendLine($"  namespace: {cnpg.Namespace}");
        sb.AppendLine("spec:");
        sb.AppendLine($"  instances: {cnpg.Instances}");
        sb.AppendLine($"  imageName: ghcr.io/cloudnative-pg/postgresql:{cnpg.PostgresVersion}");
        sb.AppendLine("  enableSuperuserAccess: true");

        // Spread instances across nodes so a single node loss can't take down the whole
        // cluster. Preferred (soft) so it degrades to co-location when there are fewer
        // nodes than instances, rather than leaving pods Pending. CNPG generates the
        // pod anti-affinity from this native block (keyed on the cnpg.io/cluster label).
        sb.AppendLine("  affinity:");
        sb.AppendLine("    enablePodAntiAffinity: true");
        sb.AppendLine("    topologyKey: kubernetes.io/hostname");
        sb.AppendLine("    podAntiAffinityType: preferred");

        // Rolling update strategy: replicas are updated first, then a switchover
        // promotes a replica to primary before updating the old primary. This gives
        // zero-downtime for minor version changes and config updates.

        sb.AppendLine("  primaryUpdateStrategy: unsupervised");
        sb.AppendLine("  primaryUpdateMethod: switchover");
        sb.AppendLine("  switchoverDelay: 600");

        // Where the monitor engine's own PodMonitor for this database already stands, the operator's own is
        // off: two monitors on one pod would double every sum. Everywhere else it stays on, as it was before
        // the engine existed, and where EntKube's Prometheus selects it the engine never makes ours. See
        // EnginesPodMonitorStandsAsync.
        //
        // Written out, never left out: a client-side apply that drops a block the last apply had
        // deletes all of spec.monitoring, a user's tls settings with it, and losing those rolls the
        // database. With the field present only the field changes: the operator removes its
        // PodMonitor, and ours, which is already there, goes on alone.
        sb.AppendLine("  monitoring:");
        sb.AppendLine(PodMonitorLine(enginesPodMonitorStands));

        // Synchronous replication requires at least 2 instances. For HA clusters,
        // we guarantee one synchronous replica so no committed transactions are lost.

        if (cnpg.Instances > 1)
        {
            sb.AppendLine("  minSyncReplicas: 1");
            sb.AppendLine("  maxSyncReplicas: 1");
        }

        sb.AppendLine("  postgresql:");
        sb.AppendLine("    parameters:");
        sb.AppendLine("      shared_buffers: \"256MB\"");
        sb.AppendLine("      max_connections: \"200\"");
        // Force WAL segment rotation at least every 5 minutes on idle clusters.
        // Without this, segments never fill (16 MB each) so WAL 9 is never archived
        // and backup-based recovery always fails with "recovery ended before target".
        if (storageLink is not null)
            sb.AppendLine("      archive_timeout: \"5min\"");
        sb.AppendLine("  storage:");
        sb.AppendLine($"    size: {cnpg.StorageSize}");

        // Use the Barman Cloud Plugin for backup/WAL archiving instead of the
        // deprecated native spec.backup.barmanObjectStore approach.

        if (storageLink is not null && s3SecretName is not null)
        {
            sb.AppendLine("  plugins:");
            sb.AppendLine("    - name: barman-cloud.cloudnative-pg.io");
            sb.AppendLine("      parameters:");
            sb.AppendLine($"        barmanObjectName: {cnpg.Name}-object-store");

            // After a major upgrade the cluster files its backups and WAL under a name of its own, and
            // every write of it must say so: left out, the cluster would point back at the archive of
            // the major before, which the Barman plugin refuses to write to ("Expected empty archive").
            if (cnpg.ArchiveServerName is not null)
            {
                sb.AppendLine($"        serverName: {cnpg.ArchiveServerName}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds the ObjectStore CRD manifest for the Barman Cloud Plugin.
    /// This replaces the deprecated inline spec.backup.barmanObjectStore config.
    /// The ObjectStore references the cluster and defines S3 destination/credentials.
    /// </summary>
    private static string BuildObjectStoreManifest(
        string clusterName, string ns, StorageLink storageLink, string s3SecretName,
        int retentionDays = 30)
    {
        StringBuilder sb = new();

        sb.AppendLine("apiVersion: barmancloud.cnpg.io/v1");
        sb.AppendLine("kind: ObjectStore");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {clusterName}-object-store");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("spec:");
        sb.AppendLine("  configuration:");
        sb.AppendLine($"    destinationPath: s3://{storageLink.BucketName}/{clusterName}/");
        sb.AppendLine($"    endpointURL: {storageLink.Endpoint}");
        sb.AppendLine("    s3Credentials:");
        sb.AppendLine("      accessKeyId:");
        sb.AppendLine($"        name: {s3SecretName}");
        sb.AppendLine("        key: ACCESS_KEY");
        sb.AppendLine("      secretAccessKey:");
        sb.AppendLine($"        name: {s3SecretName}");
        sb.AppendLine("        key: SECRET_KEY");
        sb.AppendLine("    wal:");
        sb.AppendLine("      compression: gzip");
        sb.AppendLine($"  retentionPolicy: \"{retentionDays}d\"");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a ScheduledBackup CRD manifest for automated periodic backups.
    /// Uses the pluginBarmanCloud method which works with the Barman Cloud Plugin.
    /// </summary>
    private static string BuildScheduledBackupManifest(string clusterName, string ns, string schedule)
    {
        StringBuilder sb = new();

        sb.AppendLine("apiVersion: postgresql.cnpg.io/v1");
        sb.AppendLine("kind: ScheduledBackup");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {clusterName}-scheduled");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("spec:");
        sb.AppendLine($"  schedule: \"{schedule}\"");
        sb.AppendLine("  immediate: true");
        sb.AppendLine("  backupOwnerReference: self");
        sb.AppendLine("  target: primary");
        sb.AppendLine("  method: plugin");
        sb.AppendLine("  pluginConfiguration:");
        sb.AppendLine("    name: barman-cloud.cloudnative-pg.io");
        sb.AppendLine("    parameters:");
        sb.AppendLine($"      barmanObjectName: {clusterName}-object-store");
        sb.AppendLine("  cluster:");
        sb.AppendLine($"    name: {clusterName}");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a Backup CRD manifest for an on-demand backup via the Barman Cloud Plugin.
    /// </summary>
    private static string BuildBackupManifest(string backupName, string clusterName, string ns)
    {
        StringBuilder sb = new();

        sb.AppendLine("apiVersion: postgresql.cnpg.io/v1");
        sb.AppendLine("kind: Backup");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {backupName}");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("spec:");
        sb.AppendLine("  target: primary");
        sb.AppendLine("  method: plugin");
        sb.AppendLine("  pluginConfiguration:");
        sb.AppendLine("    name: barman-cloud.cloudnative-pg.io");
        sb.AppendLine("    parameters:");
        sb.AppendLine($"      barmanObjectName: {clusterName}-object-store");
        sb.AppendLine("  cluster:");
        sb.AppendLine($"    name: {clusterName}");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a CNPG Cluster manifest that bootstraps from a Barman Cloud Plugin backup
    /// with point-in-time recovery to the specified target time.
    ///
    /// When <paramref name="backupName"/> is provided the recovery references that specific
    /// CNPG Backup CR directly — CNPG resolves the ObjectStore from the Backup and does not
    /// need an externalClusters entry. This is the preferred path when a concrete backup
    /// is selected in the UI.
    ///
    /// When <paramref name="backupName"/> is null the manifest falls back to externalClusters
    /// with the Barman Cloud Plugin referencing <paramref name="source"/>'s ObjectStore.
    /// <paramref name="sourceAlias"/> overrides the external-cluster alias (required for
    /// in-place restores where source.Name == restored.Name).
    /// </summary>
    private static string BuildRestoreManifest(
        CnpgCluster restored, CnpgCluster source, DateTime? targetTime, string s3SecretName,
        bool enginesPodMonitorStands, string? sourceAlias = null, string? barmanBackupId = null)
    {
        // Always use externalClusters — the barman-cloud plugin requires an explicit
        // ObjectStore reference to authenticate against the source backup archive.
        // The backup.name (Backup CR reference) approach does not propagate credentials
        // to the recovery pod, causing "no credentials defined" at restore time.
        string alias = sourceAlias ?? source.Name;

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: postgresql.cnpg.io/v1");
        sb.AppendLine("kind: Cluster");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {restored.Name}");
        sb.AppendLine($"  namespace: {restored.Namespace}");
        sb.AppendLine("spec:");
        sb.AppendLine($"  instances: {restored.Instances}");
        sb.AppendLine($"  imageName: ghcr.io/cloudnative-pg/postgresql:{restored.PostgresVersion}");
        // As in BuildClusterManifest: off only where the engine's monitor stands, and the block is written
        // so that a later apply changes this field and not the whole of spec.monitoring.
        sb.AppendLine("  monitoring:");
        sb.AppendLine(PodMonitorLine(enginesPodMonitorStands));
        sb.AppendLine("  postgresql:");
        sb.AppendLine("    parameters:");
        sb.AppendLine("      archive_timeout: \"5min\"");
        sb.AppendLine("  storage:");
        sb.AppendLine($"    size: {restored.StorageSize}");
        sb.AppendLine("  plugins:");
        sb.AppendLine("    - name: barman-cloud.cloudnative-pg.io");
        sb.AppendLine("      parameters:");
        sb.AppendLine($"        barmanObjectName: {restored.Name}-object-store");

        // A cluster recovered in place archives under a new name: the plugin will not let it write
        // where the backups it is recovered from lie. See CnpgCluster.ArchiveServerName.
        if (restored.ArchiveServerName is not null)
        {
            sb.AppendLine($"        serverName: {restored.ArchiveServerName}");
        }

        sb.AppendLine("  bootstrap:");
        sb.AppendLine("    recovery:");
        sb.AppendLine($"      source: {alias}");
        sb.AppendLine("      recoveryTarget:");
        if (barmanBackupId is not null)
        {
            // backupID tells barman which base backup to restore; omit targetImmediate so
            // PostgreSQL recovers to the latest available WAL then promotes. targetImmediate
            // requires the backup-end WAL record (which lives at end_lsn, start of the NEXT
            // segment) to be in S3 — that segment may not be archived if the cluster is idle.
            sb.AppendLine($"        backupID: \"{barmanBackupId}\"");
        }
        else
        {
            DateTime resolvedTarget = (targetTime ?? DateTime.UtcNow).ToUniversalTime();
            sb.AppendLine($"        targetTime: \"{resolvedTarget:yyyy-MM-ddTHH:mm:ssZ}\"");
        }
        sb.AppendLine("  externalClusters:");
        sb.AppendLine($"    - name: {alias}");
        sb.AppendLine("      plugin:");
        sb.AppendLine("        name: barman-cloud.cloudnative-pg.io");
        sb.AppendLine("        parameters:");
        sb.AppendLine($"          barmanObjectName: {source.Name}-object-store");
        // serverName tells the plugin which sub-directory of destinationPath holds the
        // source backups. Without it the plugin defaults to the NEW cluster's name and
        // finds an empty catalog because the backups live under the source cluster's name,
        // or, once the source has had a major upgrade, under the archive name it has since.
        sb.AppendLine($"          serverName: {source.ArchiveServerName ?? source.Name}");

        return sb.ToString();
    }

    // ──────── JSON Parsing ────────

    /// <summary>
    /// Parses the CNPG Cluster CRD JSON to extract phase, primary, timeline info.
    /// </summary>
    private static void ParseClusterStatus(string json, CnpgClusterDetail detail)
    {
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = doc.RootElement;

        if (root.TryGetProperty("status", out System.Text.Json.JsonElement status))
        {
            if (status.TryGetProperty("phase", out System.Text.Json.JsonElement phase))
            {
                detail.Phase = phase.GetString() ?? "Unknown";
            }

            if (status.TryGetProperty("currentPrimary", out System.Text.Json.JsonElement primary))
            {
                detail.CurrentPrimary = primary.GetString();
            }

            if (status.TryGetProperty("readyInstances", out System.Text.Json.JsonElement ready))
            {
                detail.ReadyInstances = ready.GetInt32();
            }

            if (status.TryGetProperty("currentPrimaryTimestamp", out _)
                && status.TryGetProperty("timelineID", out System.Text.Json.JsonElement timeline))
            {
                detail.CurrentTimeline = timeline.GetInt32();
            }
        }
    }

    /// <summary>
    /// Parses a kubectl "get pods -o json" response into a list of CnpgPodInfo.
    /// Determines role (primary vs replica) by comparing pod name to current primary.
    /// </summary>
    private static List<CnpgPodInfo> ParsePodList(string json, string? currentPrimary)
    {
        List<CnpgPodInfo> pods = [];
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("items", out System.Text.Json.JsonElement items))
        {
            return pods;
        }

        foreach (System.Text.Json.JsonElement item in items.EnumerateArray())
        {
            string podName = item.GetProperty("metadata").GetProperty("name").GetString() ?? "";
            string podStatus = "Unknown";
            bool ready = false;
            string? node = null;
            DateTime? startTime = null;
            int restarts = 0;

            if (item.TryGetProperty("spec", out System.Text.Json.JsonElement spec)
                && spec.TryGetProperty("nodeName", out System.Text.Json.JsonElement nodeName))
            {
                node = nodeName.GetString();
            }

            if (item.TryGetProperty("status", out System.Text.Json.JsonElement statusEl))
            {
                if (statusEl.TryGetProperty("phase", out System.Text.Json.JsonElement phaseEl))
                {
                    podStatus = phaseEl.GetString() ?? "Unknown";
                }

                if (statusEl.TryGetProperty("startTime", out System.Text.Json.JsonElement startEl))
                {
                    if (DateTime.TryParse(startEl.GetString(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed))
                    {
                        startTime = parsed;
                    }
                }

                // Sum up restart counts from all containers.

                if (statusEl.TryGetProperty("containerStatuses", out System.Text.Json.JsonElement containers))
                {
                    foreach (System.Text.Json.JsonElement container in containers.EnumerateArray())
                    {
                        if (container.TryGetProperty("restartCount", out System.Text.Json.JsonElement rc))
                        {
                            restarts += rc.GetInt32();
                        }

                        if (container.TryGetProperty("ready", out System.Text.Json.JsonElement readyEl))
                        {
                            ready = ready || readyEl.GetBoolean();
                        }
                    }
                }
            }

            // Determine role from CNPG labels or by matching against known primary.

            string role = "replica";

            if (item.TryGetProperty("metadata", out System.Text.Json.JsonElement metadata)
                && metadata.TryGetProperty("labels", out System.Text.Json.JsonElement labels)
                && labels.TryGetProperty("cnpg.io/instanceRole", out System.Text.Json.JsonElement roleLabel))
            {
                role = roleLabel.GetString() ?? "replica";
            }
            else if (podName == currentPrimary)
            {
                role = "primary";
            }

            pods.Add(new CnpgPodInfo
            {
                Name = podName,
                Role = role,
                Status = podStatus,
                Ready = ready,
                Node = node,
                StartTime = startTime,
                Restarts = restarts
            });
        }

        // Sort: primary first, then replicas by name.

        return [.. pods.OrderBy(p => p.Role == "primary" ? 0 : 1).ThenBy(p => p.Name)];
    }
}

/// <summary>
/// Whether the monitor engine's own monitor for one target stands on a cluster right now: the one question that
/// decides whether an operator's or a chart's own monitor (CNPG's PodMonitor, Keycloak's ServiceMonitor) may be
/// switched off. Asked by the callers, read through the cluster-client seam, so the builders stay pure.
///
/// <para><b>Why "ours stands" and not "EntKube's Prometheus serves the cluster".</b> The planner makes ours only
/// where nothing else scrapes the target. Where EntKube's Prometheus selects the operator's monitor, it sees the
/// target covered and never makes ours, so the operator's stays on and goes on scraping. Where it does not select
/// it (an older kube-prometheus-stack that selects by its release label), the planner makes ours, and the next
/// re-apply (the drift banner, a backup, an upgrade) switches the operator's off; an unselected monitor beside ours
/// doubles nothing in the meantime. Where the planner makes nothing at all (no catalog Prometheus, a sharded or
/// ambiguous one, a selector it cannot evaluate), ours does not stand and a working monitor is never removed. And
/// where ours outlives the catalog's Prometheus (kube-prometheus-stack uninstalling, its row removed), ours still
/// stands, so the operator's is not switched back on beside it.</para>
///
/// <para><b>Ours is the planner's word.</b> The engine's name for that target, in the target's namespace, and ours by
/// the rule the planner prunes and keeps by. This class only reads (<see cref="KindIsServedAsync"/>,
/// <see cref="ListAsync"/>); each caller decides by asking <see cref="ScrapeMonitors.ScrapeMonitorIdentity.Stands"/> of
/// what was listed, the very function the planner's own rule is, so the handover can never call a monitor ours that
/// the planner would not keep, or the other way round. That takes in the planner's one exception too: an unlabelled
/// monitor that one the engine wants takes over (<see cref="ScrapeMonitors.ScrapeTargetCatalog"/> marks only
/// RabbitMQ's so, which has no handover; were CNPG's or Keycloak's ever marked, handing over to it keeps a double
/// from following, at the price of a gap of one pass where the planner then prunes it).</para>
///
/// <para><b>Unknown is an exception.</b> A cluster that does not serve the monitor kind at all is an answer (no CRD,
/// so nothing of ours can stand). Every other failed or unreadable answer throws, and the caller's action fails whole
/// rather than switching a monitor on or off on a guess.</para>
/// </summary>
public static class EngineMonitorOnCluster
{
    private const string CrdResource = "customresourcedefinitions.apiextensions.k8s.io";

    /// <summary>
    /// The engine's monitor for one CNPG cluster, named as the engine's catalog names it. Only the name and the
    /// namespace go into it; the ids of the summary are not part of the answer.
    /// </summary>
    public static ScrapeMonitors.MonitorSpec ForPostgres(string name, string ns)
        => ScrapeMonitors.ScrapeMonitorIdentity.MonitorsFor(
                new EntKube.Contracts.DataServices.ManagedServiceSummary(
                    Guid.Empty, Guid.Empty, Guid.Empty, EntKube.Contracts.DataServices.ManagedServiceKind.Postgres,
                    name, ns, EntKube.Contracts.DataServices.ManagedServiceStatus.Running,
                    IsOperatorManaged: true, IsInCluster: true, HasExporter: false))
            .Single();

    /// <summary>
    /// The engine's monitor for one installed component, as the engine's catalog gives it; null where the engine
    /// makes none for it (no namespace recorded, a chart it does not monitor).
    /// </summary>
    /// <remarks>Whatever its status: the name does not depend on it, and an apply runs while it is Installing.</remarks>
    public static ScrapeMonitors.MonitorSpec? ForComponent(EntKube.Contracts.Catalog.InstalledComponent component)
        => ScrapeMonitors.ScrapeMonitorIdentity.MonitorsFor(component).FirstOrDefault();

    /// <summary>The resource kubectl names a monitor kind by.</summary>
    public static string Resource(ScrapeMonitors.MonitorKind kind)
        => kind == ScrapeMonitors.MonitorKind.PodMonitor
            ? "podmonitors.monitoring.coreos.com"
            : "servicemonitors.monitoring.coreos.com";

    /// <summary>Whether the cluster serves the Prometheus Operator's kind at all. Absent is false; a failed read throws.</summary>
    public static Task<bool> KindIsServedAsync(
        Clusters.IClusterClient cluster, ScrapeMonitors.MonitorKind kind, CancellationToken ct)
        => cluster.ResourceExistsAsync(CrdResource, Resource(kind), "", ct);

    /// <summary>
    /// Every monitor of <paramref name="kind"/> in <paramref name="ns"/>, whoever wrote it, with its name, labels and
    /// spec as the API server lists them. Nothing is filtered here: which of them is ours is
    /// <see cref="ScrapeMonitors.ScrapeMonitorIdentity.Stands"/>, asked of the answer. Ask <see cref="KindIsServedAsync"/> first; a list of a kind the cluster does not serve
    /// is a failed read like any other, and throws.
    /// </summary>
    public static async Task<IReadOnlyList<ScrapeMonitors.LiveMonitor>> ListAsync(
        Clusters.IClusterClient cluster, ScrapeMonitors.MonitorKind kind, string ns, CancellationToken ct)
    {
        string json = await cluster.GetJsonAsync(Resource(kind), ns, "", ct);

        try
        {
            System.Text.Json.Nodes.JsonArray items =
                System.Text.Json.Nodes.JsonNode.Parse(json ?? "")?["items"] as System.Text.Json.Nodes.JsonArray
                ?? throw new FormatException("the answer holds no list of monitors");

            return [.. items.Select(item => Listed(kind, item))];
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The {Resource(kind)} in {ns} on {cluster.ClusterName} could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>One listed monitor. Anything that is not the shape every monitor has is an answer that cannot be read.</summary>
    private static ScrapeMonitors.LiveMonitor Listed(ScrapeMonitors.MonitorKind kind, System.Text.Json.Nodes.JsonNode? item)
    {
        if (item?["metadata"] is not System.Text.Json.Nodes.JsonObject meta
            || Text(meta["name"]) is not { Length: > 0 } name
            || Text(meta["namespace"]) is not { Length: > 0 } itsNamespace)
        {
            throw new FormatException("a monitor in the list has no name or namespace");
        }

        Dictionary<string, string> labels = new(StringComparer.Ordinal);
        switch (meta["labels"])
        {
            case null:
                break;
            case System.Text.Json.Nodes.JsonObject pairs:
                foreach ((string key, System.Text.Json.Nodes.JsonNode? value) in pairs)
                {
                    labels[key] = Text(value) ?? throw new FormatException($"the label {key} of {name} is not a text");
                }
                break;
            default:
                throw new FormatException($"the labels of {name} are not a map");
        }

        // The spec, for the one rule's takeover of an unlabelled monitor, which compares what it selects.
        System.Text.Json.Nodes.JsonObject spec = item["spec"] switch
        {
            null => [],
            System.Text.Json.Nodes.JsonObject given => (System.Text.Json.Nodes.JsonObject)given.DeepClone(),
            _ => throw new FormatException($"the spec of {name} is not an object"),
        };

        return new ScrapeMonitors.LiveMonitor(
            new ScrapeMonitors.MonitorIdentity(kind, itsNamespace, name), labels, new Dictionary<string, string>(), spec);
    }

    private static string? Text(System.Text.Json.Nodes.JsonNode? node)
        => node is System.Text.Json.Nodes.JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? value.GetValue<string>()
            : null;
}
