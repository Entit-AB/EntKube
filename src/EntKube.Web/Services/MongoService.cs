using EntKube.Web.Services.ClusterChanges;
using System.Security.Cryptography;
using System.Text;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Manages the full lifecycle of MongoDB Community Operator clusters — from creation
/// through backup, restore, upgrade, database management, and deletion. Each operation
/// translates high-level intent into Kubernetes CRD manifests or Jobs applied to the
/// cluster where the MongoDB Community Operator is running.
///
/// The service owns the MongoCluster, MongoDatabase, and MongoBackup records in the
/// database. It coordinates with VaultService to store database credentials and tag
/// them for Kubernetes sync so applications can consume them as K8s Secrets.
///
/// Backups are implemented as Kubernetes Jobs: an init container runs mongodump and
/// writes to an emptyDir volume, then the main container uploads the archive to S3
/// using the aws-cli image. Restores reverse this process. No PITR — recovery is to
/// the point in time of the selected backup dump.
/// </summary>
public class MongoService(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    VaultService vaultService,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.Delivery.IDeliveryApi delivery,
    EntKube.Web.Services.ClusterChanges.IClusterChangeGate gate)
{
    /// <summary>
    /// A client for one of the tenant's clusters, or a refusal that says why. Keeps the cluster
    /// credential inside Fleet rather than handing it to every call here — see
    /// docs/decomposition.md §4.0.1.
    /// </summary>
    private async Task<Clusters.IClusterClient> ClusterFor(
        Guid tenantId, Guid clusterId, CancellationToken ct)
        => await clusters.ForAsync(tenantId, clusterId, ct)
           ?? throw new InvalidOperationException(
               "The cluster has no stored kubeconfig, or does not belong to this tenant, "
               + "so nothing can be applied to it.");

    // ──────── Live storage ────────

    /// <summary>
    /// Reads the storage a MongoDB cluster has right now: the StatefulSet's <c>data-volume</c>
    /// claim template (or, when the StatefulSet cannot be read, the MongoDBCommunity resource's),
    /// every claim the StatefulSet owns, each claim's bound volume and the storage class. Each
    /// read is best-effort. Returns null only when neither a template nor any claim was seen.
    /// </summary>
    /// <param name="communityJson">The MongoDBCommunity resource, when the caller already has it.</param>
    private static async Task<MongoStorageSnapshot?> ReadLiveStorageAsync(
        Clusters.IClusterClient client, MongoCluster mongo, string? communityJson, CancellationToken ct)
    {
        MongoStorageSnapshot snapshot = new();

        try
        {
            (snapshot.TemplateSize, snapshot.StorageClass) = MongoStorage.ReadStatefulSetTemplate(
                await client.GetJsonAsync($"statefulset/{mongo.Name}", mongo.Namespace, ct: ct));

            if (snapshot.TemplateSize is not null)
            {
                snapshot.TemplateSource = "StatefulSet";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        if (snapshot.TemplateSize is null)
        {
            try
            {
                communityJson ??= await client.GetJsonAsync(
                    $"mongodbcommunity.mongodbcommunity.mongodb.com/{mongo.Name}", mongo.Namespace, ct: ct);
                (snapshot.TemplateSize, string? sc) = MongoStorage.ReadCommunityTemplate(communityJson);
                snapshot.StorageClass ??= sc;

                if (snapshot.TemplateSize is not null)
                {
                    snapshot.TemplateSource = "MongoDBCommunity";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        try
        {
            snapshot.Volumes = MongoStorage.ReadClaims(
                await client.GetJsonAsync("persistentvolumeclaims", mongo.Namespace, ct: ct), mongo.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        if (snapshot.TemplateSize is null && snapshot.Volumes.Count == 0)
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

        snapshot.StorageClass ??= snapshot.DataVolumes.FirstOrDefault()?.StorageClass;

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
    /// Brings the stored <see cref="MongoCluster.StorageSize"/> into line with what the cluster
    /// holds before anything is decided from it, and saves the correction. When the cluster cannot
    /// be read the stored value stands, because an unread size is no reason to guess.
    /// </summary>
    /// <param name="db">The context <paramref name="mongo"/> is tracked by.</param>
    private async Task<MongoStorageSnapshot?> AlignStorageSizeAsync(
        DataServicesDbContext db, MongoCluster mongo, Clusters.IClusterClient client,
        CancellationToken ct, string? communityJson = null)
    {
        MongoStorageSnapshot? snapshot = await ReadLiveStorageAsync(client, mongo, communityJson, ct);
        string? live = snapshot?.EffectiveSize;

        if (live is not null && !string.Equals(live, mongo.StorageSize, StringComparison.Ordinal))
        {
            mongo.StorageSize = live;
            await db.SaveChangesAsync(ct);
        }

        return snapshot;
    }

    /// <summary>
    /// The <c>data-volume</c> size a re-applied manifest must carry: the one the StatefulSet was
    /// created with. Its claim templates are immutable, so a manifest carrying anything else
    /// either is refused or makes the operator fail every later StatefulSet update. That held
    /// whether the stored size was stale (smaller) or had been raised by a claim resize (larger).
    /// Only a cluster that cannot be read falls back to the stored size.
    /// </summary>
    private static string ManifestDataVolumeSize(MongoCluster mongo, MongoStorageSnapshot? snapshot) =>
        snapshot?.TemplateSize ?? mongo.StorageSize;

    /// <summary>
    /// The detail view's storage: shown from the cluster, and the stored size corrected to match.
    /// Reading the cluster is not a change to it, so nothing here asks for acknowledgment.
    ///
    /// <para>The correction is saved through its own context. The caller's context tracks the
    /// cluster with its databases, which <see cref="PersistDiscoveredMetadataAsync"/> appends to
    /// in memory, and saving that context would insert those rows a second time. Never fatal: a
    /// failure here leaves the stored size and the rest of the detail as they were.</para>
    /// </summary>
    private async Task ReadAndRecordLiveStorageAsync(
        MongoCluster cluster, MongoClusterDetail detail, string communityJson, CancellationToken ct)
    {
        try
        {
            Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);
            detail.Storage = await ReadLiveStorageAsync(client, cluster, communityJson, ct);

            if (detail.Storage?.EffectiveSize is string live
                && !string.Equals(live, cluster.StorageSize, StringComparison.Ordinal))
            {
                using DataServicesDbContext storageDb = dbFactory.CreateDbContext();
                MongoCluster? record = await storageDb.MongoClusters
                    .FirstOrDefaultAsync(c => c.Id == cluster.Id && c.TenantId == cluster.TenantId, ct);

                if (record is not null)
                {
                    record.StorageSize = live;
                    await storageDb.SaveChangesAsync(ct);
                    cluster.StorageSize = live;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    // ──────── Cluster Lifecycle ────────

    /// <summary>
    /// Creates a new managed MongoDB cluster via the Community Operator. Validates that
    /// the operator is installed on the target cluster, then generates the MongoDBCommunity
    /// CRD manifest and applies it. If a storage link is provided, syncs S3 credentials
    /// to a K8s Secret so backup Jobs can access the bucket.
    /// </summary>
    public async Task<MongoCluster> CreateClusterAsync(
        Guid tenantId,
        Guid kubernetesClusterId,
        string name,
        string ns,
        int members,
        string storageSize,
        Guid? storageLinkId,
        string? backupSchedule,
        int retentionDays = 30,
        int maxBackups = 20,
        string mongoVersion = "8.3.2",
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        // Verify the MongoDB Community Operator is installed on the target cluster.

        // Kept exactly as it was, column by column. The aliases are NOT symmetrical — the two
        // names are accepted as Name or ReleaseName, while the chart is only ever
        // "community-operator" — so a contract method that matched every key against every column
        // would answer true for installations this never accepted.
        bool operatorInstalled =
            (await catalog.GetComponentsForClusterAsync(tenantId, kubernetesClusterId, ct))
            .Any(c => (c.Name == "mongodb-community-operator" || c.Name == "mongodb-operator"
                    || c.ReleaseName == "mongodb-community-operator" || c.ReleaseName == "mongodb-operator"
                    || c.HelmChartName == "community-operator")
                   && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);

        if (!operatorInstalled)
        {
            throw new InvalidOperationException(
                "MongoDB Community Operator is not installed on this cluster. Install it first from the Components tab.");
        }

        // Before anything is written, we make sure EntKube has a way into the Kubernetes cluster,
        // and that it is this tenant's. Without one nothing below could be applied, so the record
        // and the admin password would stay behind for a cluster that is never made, listed as
        // "Creating" and holding its name against a retry. Asked first, a cluster we cannot reach
        // leaves nothing at all.

        Clusters.IClusterClient kubernetes = await ClusterFor(tenantId, kubernetesClusterId, ct);

        // Load backup storage details if configured.

        StorageLink? storageLink = null;

        // A schedule without a bucket produces no CronJob at all, so the cluster would come up
        // advertising a backup schedule that can never run. Refuse it at the source instead.
        if (!string.IsNullOrWhiteSpace(backupSchedule) && !storageLinkId.HasValue)
        {
            throw new InvalidOperationException(
                "Assign backup storage (an S3 bucket) to schedule backups — " +
                "the scheduled job has nowhere to upload the dump.");
        }

        if (storageLinkId.HasValue)
        {
            storageLink = await db.StorageLinks
                .FirstOrDefaultAsync(s => s.Id == storageLinkId.Value && s.TenantId == tenantId, ct);
        }

        // Create the database record.

        MongoCluster mongoCluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            KubernetesClusterId = kubernetesClusterId,
            Name = name,
            Namespace = ns,
            MongoVersion = string.IsNullOrWhiteSpace(mongoVersion) ? "8.3.2" : mongoVersion.Trim(),
            Members = members,
            StorageSize = storageSize,
            StorageLinkId = storageLinkId,
            BackupSchedule = backupSchedule,
            RetentionDays = retentionDays,
            MaxBackups = maxBackups,
            Status = MongoClusterStatus.Creating
        };

        db.MongoClusters.Add(mongoCluster);
        await db.SaveChangesAsync(ct);

        // If backup storage is configured, ensure the S3 credentials are synced
        // to Kubernetes so backup Jobs can access the bucket.

        string? s3SecretName = null;

        if (storageLink is not null)
        {
            s3SecretName = $"{name}-s3-credentials";
        }

        // Generate an admin password. Store it in the vault (encrypted, linked to this
        // cluster, with K8s sync enabled) and also apply the K8s Secret immediately so
        // the Community Operator can find it before it processes the MongoDBCommunity CRD.

        string adminPassword = GeneratePassword();
        string adminK8sSecretName = $"{name}-admin-password";

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await vaultService.SetMongoClusterSecretAsync(
            tenantId, mongoCluster.Id, "ADMIN_PASSWORD", adminPassword,
            adminK8sSecretName, ns, ct);

        string adminSecretManifest = BuildAdminSecretManifest(name, ns, adminPassword);
        string clusterManifest = BuildClusterManifest(mongoCluster);

        // The asking tenant, not the row's own — see the note in KafkaService.CreateClusterAsync:
        // this loaded the cluster by id with no tenant predicate and then checked that row against
        // itself, while `tenantId` was in scope and already used for the vault writes above.
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("create a MongoDB cluster");

        await kubernetes.EnsureNamespaceAsync(ns, ct);

        // The Community Operator sets serviceAccountName: mongodb-database on every pod it creates.
        // It only creates this ServiceAccount in its own installation namespace, so when the MongoDB
        // resource lives in a different namespace the pod admission fails with "serviceaccount not found".
        // We apply the ServiceAccount ourselves so it always exists in the target namespace.
        await kubernetes.ApplyManifestAsync(BuildServiceAccountManifest(ns), ct);

        if (storageLink is not null && s3SecretName is not null)
        {
            await EnsureStorageSecretsInK8sAsync(
                tenantId, storageLink, s3SecretName, ns,
                kubernetes, ct);
        }

        await kubernetes.ApplyManifestAsync(adminSecretManifest, ct);
        await kubernetes.ApplyManifestAsync(clusterManifest, ct);

        if (!string.IsNullOrEmpty(backupSchedule) && storageLink is not null && s3SecretName is not null)
        {
            string cronManifest = BuildScheduledBackupCronJobManifest(mongoCluster, storageLink, s3SecretName);
            await kubernetes.ApplyManifestAsync(cronManifest, ct);
        }

        return mongoCluster;
    }

    /// <summary>
    /// Removes an externally-registered MongoDB cluster from EntKube without touching
    /// any Kubernetes resources. Use when the cluster was registered (not created) and
    /// the user wants to remove it from EntKube only.
    /// </summary>
    public async Task UnregisterClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        foreach (MongoDatabase database in mongo.Databases)
            await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);

        await DeleteClusterSecretsAsync(tenantId, mongo.Id, ct);

        db.MongoClusters.Remove(mongo);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Deletes a managed MongoDB cluster from Kubernetes and removes all associated
    /// records (databases, backups, vault secrets).
    /// </summary>
    public async Task DeleteClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        // Attempt to delete the K8s resources. If the cluster never actually deployed
        // or the K8s API is unreachable, we still proceed with removing the DB record.

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("delete a MongoDB cluster");

        try
        {
            await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).DeleteManifestAsync(
                "mongodbcommunity.mongodbcommunity.mongodb.com", mongo.Name, mongo.Namespace,
                 ct);
            await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).DeleteManifestAsync(
                "secret", $"{mongo.Name}-admin-password", mongo.Namespace,
                 ct);
            if (!string.IsNullOrEmpty(mongo.BackupSchedule))
            {
                await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).DeleteManifestAsync(
                    "cronjob", $"{mongo.Name}-scheduled-backup", mongo.Namespace,
                     ct);
            }
        }
        catch (Exception)
        {
            // K8s operations failed — proceed with local cleanup regardless.
        }

        // Remove vault secrets for all databases in this cluster.

        foreach (MongoDatabase database in mongo.Databases)
        {
            await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);
        }

        // Remove cluster-level vault secrets (admin password, etc.).

        await DeleteClusterSecretsAsync(tenantId, mongo.Id, ct);

        // Remove the cluster record (cascades to databases and backups).

        db.MongoClusters.Remove(mongo);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Updates backup settings (schedule, retention, max backup count) for an existing cluster.
    /// Saves the values to the database and re-applies or removes the scheduled backup CronJob.
    /// </summary>
    public async Task UpdateBackupSettingsAsync(
        Guid tenantId, Guid mongoClusterId,
        string? schedule, int retentionDays, int maxBackups,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        string? normalizedSchedule = string.IsNullOrWhiteSpace(schedule) ? null : schedule.Trim();

        // The scheduled backup is a CronJob that dumps and uploads to S3. With no bucket there
        // is nowhere to upload, so no CronJob is created — storing the schedule anyway left the
        // UI showing a schedule that could never fire, which reads as "backups are broken".
        if (normalizedSchedule is not null && mongo.StorageLink is null)
            throw new InvalidOperationException(
                "Assign backup storage (an S3 bucket) to this cluster before scheduling backups — " +
                "the scheduled job has nowhere to upload the dump.");

        mongo.BackupSchedule = normalizedSchedule;
        mongo.RetentionDays = retentionDays;
        mongo.MaxBackups = maxBackups > 0 ? maxBackups : 20;
        await db.SaveChangesAsync(ct);

        string? s3SecretName = mongo.StorageLinkId.HasValue ? $"{mongo.Name}-s3-credentials" : null;

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("update MongoDB backup settings");

        if (!string.IsNullOrWhiteSpace(mongo.BackupSchedule) && mongo.StorageLink is not null && s3SecretName is not null)
        {
            // The bucket may have been assigned after the cluster was created, in which case the
            // credentials Secret the CronJob mounts does not exist yet and every run would fail
            // to start its upload container.
            await EnsureStorageSecretsInK8sAsync(
                tenantId, mongo.StorageLink, s3SecretName, mongo.Namespace,
                await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct), ct);

            string cronManifest = BuildScheduledBackupCronJobManifest(mongo, mongo.StorageLink, s3SecretName);
            await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ApplyManifestAsync(cronManifest, ct);
        }
        else if (mongo.StorageLink is not null)
        {
            try
            {
                await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).DeleteManifestAsync(
                    "cronjob", $"{mongo.Name}-scheduled-backup", mongo.Namespace,
                     ct);
            }
            catch (Exception)
            {
                // CronJob may not exist yet — ignore.
            }
        }
    }

    /// <summary>
    /// Reads the scheduled-backup CronJob as it exists on the cluster, so a configured schedule
    /// can be checked against reality instead of assumed. A stored schedule only means EntKube
    /// intends one — the CronJob is what actually fires.
    /// </summary>
    public async Task<MongoScheduledBackupStatus> GetScheduledBackupStatusAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        if (string.IsNullOrWhiteSpace(mongo.BackupSchedule))
            return new MongoScheduledBackupStatus { Problem = "No backup schedule configured." };

        if (mongo.StorageLink is null)
            return new MongoScheduledBackupStatus
            {
                Problem = "No backup storage assigned, so no CronJob was created — a scheduled dump " +
                          "has nowhere to upload. Assign an S3 bucket, then save the schedule again."
            };

        Clusters.IClusterClient? reachable =
            await clusters.ForAsync(mongo.TenantId, mongo.KubernetesClusterId, ct);

        if (reachable is null)
            return new MongoScheduledBackupStatus { Problem = "Cluster has no kubeconfig configured." };

        string cronJobName = $"{mongo.Name}-scheduled-backup";

        try
        {
            string json = await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).GetJsonAsync(
                "cronjob", mongo.Namespace, ct: ct);

            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out System.Text.Json.JsonElement items))
                return new MongoScheduledBackupStatus { Problem = "Could not read CronJobs from the namespace." };

            foreach (System.Text.Json.JsonElement item in items.EnumerateArray())
            {
                string? name = item.GetProperty("metadata").TryGetProperty("name", out System.Text.Json.JsonElement n)
                    ? n.GetString() : null;
                if (name != cronJobName) continue;

                System.Text.Json.JsonElement spec = item.GetProperty("spec");
                bool suspended = spec.TryGetProperty("suspend", out System.Text.Json.JsonElement susp)
                                 && susp.ValueKind == System.Text.Json.JsonValueKind.True;

                DateTime? lastSchedule = ReadTime(item, "status", "lastScheduleTime");
                DateTime? lastSuccess  = ReadTime(item, "status", "lastSuccessfulTime");

                int active = 0;
                if (item.TryGetProperty("status", out System.Text.Json.JsonElement status)
                    && status.TryGetProperty("active", out System.Text.Json.JsonElement act)
                    && act.ValueKind == System.Text.Json.JsonValueKind.Array)
                    active = act.GetArrayLength();

                return new MongoScheduledBackupStatus
                {
                    Exists = true,
                    AppliedSchedule = spec.TryGetProperty("schedule", out System.Text.Json.JsonElement sch) ? sch.GetString() : null,
                    Suspended = suspended,
                    LastScheduleTime = lastSchedule,
                    LastSuccessfulTime = lastSuccess,
                    ActiveJobs = active,
                    Problem = suspended
                        ? "The CronJob is suspended, so it will not fire until it is resumed."
                        : lastSchedule is null
                            ? "The CronJob exists but has not fired yet — it runs at the next matching time."
                            : null
                };
            }

            return new MongoScheduledBackupStatus
            {
                Problem = $"No CronJob named '{cronJobName}' in namespace {mongo.Namespace}. " +
                          "Save the backup settings again to create it."
            };
        }
        catch (Exception ex)
        {
            return new MongoScheduledBackupStatus { Problem = $"Could not read the CronJob: {ex.Message}" };
        }
    }

    private static DateTime? ReadTime(System.Text.Json.JsonElement root, string section, string field)
    {
        if (!root.TryGetProperty(section, out System.Text.Json.JsonElement obj)) return null;
        if (!obj.TryGetProperty(field, out System.Text.Json.JsonElement value)) return null;
        return DateTime.TryParse(value.GetString(), null,
            System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed) ? parsed : null;
    }

    /// <summary>
    /// Every backup EntKube knows of for a cluster, newest first, for a caller that has no page.
    ///
    /// <para>The cluster's backup Jobs are read first: they say which backups ran and how they
    /// ended. Those not yet recorded are recorded, as the page records them, and then the list is
    /// what EntKube has recorded, which still holds backups whose Jobs Kubernetes has removed.</para>
    ///
    /// <para>Unlike the page's visit, this deletes nothing: no backup past the retention window is
    /// removed, and no Job is started to remove an archive. When the Jobs cannot be read we say
    /// so, because a list of what happened to be recorded could show a backup Running that failed
    /// long ago.</para>
    /// </summary>
    public async Task<List<MongoBackup>> ListBackupsAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        // First we ask the cluster which backup Jobs it has and how each one ended.
        List<MongoBackup> jobs;

        try
        {
            jobs = await ListBackupJobsAsync(mongo, ct);
        }
        catch (Exception unread) when (unread is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The backup Jobs of {mongo.Name} could not be read, so whether its backups ran is not known: {unread.Message}",
                unread);
        }

        // Then we record what we learned, so a backup outlives its Job, which Kubernetes removes
        // after a day or a week.
        await PersistMongoBackupsAsync(mongo.Id, jobs, ct);

        // The answer is every recorded backup, the newest first.
        return await db.MongoBackups.AsNoTracking()
            .Where(b => b.MongoClusterId == mongo.Id)
            .OrderByDescending(b => b.StartedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Removes the oldest completed backup Jobs from Kubernetes beyond the MaxBackups limit.
    /// Does not affect backup data in S3 — use S3 lifecycle rules for that.
    /// </summary>
    public async Task<int> CleanupOldBackupsAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        // Every backup Job of the cluster, because the oldest are the ones to go, and not the
        // page's list: that holds only the newest twenty inside the retention window, so with the
        // default maximum of twenty it never held one too many. If the Jobs cannot be listed we
        // say so: "nothing to clean up" would be a claim about backups nobody saw.
        List<MongoBackup> backups;

        try
        {
            backups = await ListBackupJobsAsync(mongo, ct);
        }
        catch (Exception unlisted) when (unlisted is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The backups of {mongo.Name} could not be listed, so none were removed: {unlisted.Message}", unlisted);
        }

        int limit = mongo.MaxBackups > 0 ? mongo.MaxBackups : 20;

        List<MongoBackup> completed = backups
            .Where(b => b.Status == MongoBackupStatus.Completed)
            .OrderByDescending(b => b.StartedAt)
            .ToList();

        if (completed.Count <= limit)
            return 0;

        List<MongoBackup> toDelete = completed.Skip(limit).ToList();
        int deleted = 0;

        foreach (MongoBackup backup in toDelete)
        {
            try
            {
                await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).DeleteManifestAsync("Job", backup.Name, mongo.Namespace, ct);

                MongoBackup? dbRecord = await db.MongoBackups
                    .FirstOrDefaultAsync(b => b.MongoClusterId == mongoClusterId && b.Name == backup.Name, ct);
                if (dbRecord is not null)
                    db.MongoBackups.Remove(dbRecord);

                deleted++;
            }
            catch (Exception)
            {
                // Continue with remaining backups if one deletion fails.
            }
        }

        if (deleted > 0)
            await db.SaveChangesAsync(ct);

        return deleted;
    }

    /// <summary>
    /// Upgrades a MongoDB cluster to a new version. Updates spec.version in the CRD —
    /// the Community Operator performs a rolling upgrade of replica set members.
    /// </summary>
    public async Task UpgradeClusterAsync(
        Guid tenantId, Guid mongoClusterId, string targetVersion, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        // Before anything is written down or sent, the version is held to what the data can be
        // opened with. Nothing above has changed anything, so a refusal here leaves the cluster
        // exactly as it was.
        RequireReachableVersion(mongo.MongoVersion, targetVersion);

        mongo.MongoVersion = targetVersion;
        mongo.Status = MongoClusterStatus.Upgrading;
        await db.SaveChangesAsync(ct);

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("upgrade a MongoDB cluster");

        if (mongo.IsExternal)
        {
            // External clusters: patch only spec.version to avoid clobbering existing spec.users and other config.
            string versionFull = targetVersion.Count(c => c == '.') < 2
                ? targetVersion + ".0"
                : targetVersion;

            string jsonPatch = $"{{\"spec\":{{\"version\":\"{versionFull}\"}}}}";
            await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).PatchJsonAsync(
                "mongodbcommunity", mongo.Name, mongo.Namespace,
                jsonPatch, ct);
        }
        else
        {
            string? s3SecretName = mongo.StorageLinkId.HasValue ? $"{mongo.Name}-s3-credentials" : null;
            Clusters.IClusterClient client = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);
            MongoStorageSnapshot? storage = await AlignStorageSizeAsync(db, mongo, client, ct);
            string manifest = BuildClusterManifest(mongo, ManifestDataVolumeSize(mongo, storage));

            await client.ApplyManifestAsync(manifest, ct);

            // Re-apply the CronJob so the mongodump image version stays in sync.
            if (!string.IsNullOrEmpty(mongo.BackupSchedule) && mongo.StorageLink is not null && s3SecretName is not null)
            {
                string cronManifest = BuildScheduledBackupCronJobManifest(mongo, mongo.StorageLink, s3SecretName);
                await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ApplyManifestAsync(cronManifest, ct);
            }
        }
    }

    /// <summary>
    /// A version a cluster's members can be moved to by changing the version alone: the release
    /// series they run, a patch either way, or the next series. Anything else is refused.
    ///
    /// <para>A MongoDB binary will not start on data files whose feature compatibility version is
    /// newer than it knows, and the compatibility version moves on with each release. So an older
    /// series cannot open the data ("UPGRADE PROBLEM: Found an invalid featureCompatibilityVersion
    /// document"), and a series two releases on cannot either. Reproduced on a real replica set:
    /// asked for 7.0.14 on 8.0.12, the operator rolled the first member onto 7.0, it crash-looped,
    /// and the operator stopped there with the set a member short and the cluster Pending. A cluster
    /// with one member would have been down. The way back to an older release is a restore into a
    /// new cluster on it.</para>
    /// </summary>
    internal static void RequireReachableVersion(string running, string asked)
    {
        if (!TryReadSeries(asked, out int askedMajor, out int askedMinor))
        {
            throw new InvalidOperationException($"'{asked}' is not a MongoDB version. Give a version such as 8.2.9.");
        }

        // A version EntKube cannot read for the cluster itself leaves nothing to compare, so the
        // operator's own refusal is all there is; that was the case before this check, too.
        if (!TryReadSeries(running, out int runningMajor, out int runningMinor))
        {
            return;
        }

        bool older = askedMajor < runningMajor || (askedMajor == runningMajor && askedMinor < runningMinor);

        if (older)
        {
            throw new InvalidOperationException(
                $"MongoDB {running} cannot be taken back to the older {asked} by changing its version: once its data is at " +
                $"feature compatibility {runningMajor}.{runningMinor}, {asked} cannot open it. Restore a backup into a new cluster on {asked} instead.");
        }

        if (askedMajor > runningMajor + 1)
        {
            throw new InvalidOperationException(
                $"MongoDB {running} cannot go straight to {asked}: each release opens only the data of the one before it. " +
                $"Upgrade to {runningMajor + 1}.0 first, then to {asked}.");
        }
    }

    /// <summary>The release series of a version written as major.minor or major.minor.patch.</summary>
    private static bool TryReadSeries(string? version, out int major, out int minor)
    {
        major = 0;
        minor = 0;

        string[] parts = (version ?? "").Trim().Split('.');

        if (parts.Length is not (2 or 3) || parts.Any(p => p.Length == 0 || !p.All(char.IsAsciiDigit)))
        {
            return false;
        }

        return int.TryParse(parts[0], out major) && int.TryParse(parts[1], out minor);
    }

    /// <summary>
    /// Triggers a rolling restart of a MongoDB cluster by bumping a pod-template annotation on
    /// the MongoDBCommunity CR. The Community Operator merges spec.statefulSet into the
    /// generated StatefulSet, so the changed template drives a StatefulSet rolling update —
    /// letting the scheduler re-place members according to the cluster's anti-affinity.
    /// </summary>
    public async Task RestartClusterAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        // Bump a pod-template annotation on the MongoDBCommunity CR. The Community Operator
        // merges spec.statefulSet into the generated StatefulSet, so changing the pod template
        // triggers a StatefulSet rolling update — recreating members one at a time and letting
        // the scheduler re-place them according to the cluster's anti-affinity.
        // Non-interpolated raw string (the trailing brace run is too long for $-interpolation),
        // with the timestamp substituted in afterwards.
        string patch = """
            {"spec":{"statefulSet":{"spec":{"template":{"metadata":{"annotations":{"kubectl.kubernetes.io/restartedAt":"__TS__"}}}}}}}
            """.Replace("__TS__", DateTime.UtcNow.ToString("O"));

        await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).PatchJsonAsync(
            "mongodbcommunity.mongodbcommunity.mongodb.com", mongo.Name, mongo.Namespace, patch,
             ct);
    }

    /// <summary>
    /// Resizes a running MongoDB cluster. Two independent operations can be triggered:
    ///
    /// CPU/Memory — updates the DB record and re-applies the MongoDBCommunity manifest.
    /// The Community Operator propagates the change to the StatefulSet pod template and
    /// performs a rolling restart, so the cluster stays available throughout.
    ///
    /// Storage — patches each data claim the StatefulSet owns, as listed live (bypasses the
    /// immutable StatefulSet volumeClaimTemplate, which the manifest keeps at the size the
    /// StatefulSet was created with). Requires the StorageClass to have
    /// allowVolumeExpansion: true. The kubelet expands the filesystem without restarting
    /// the pod when online expansion is supported; otherwise, a pod restart is required.
    /// StorageSize on the DB record is updated on success.
    ///
    /// Storage is judged against what the cluster holds, not the stored size, which went stale
    /// when volumes were grown outside EntKube. Asking for the current size changes nothing.
    /// Every refusal comes before anything is written: a size that would shrink, a size that
    /// is not a quantity, growing when the claims cannot be read, or a storage class that
    /// cannot expand.
    ///
    /// Either set of changes can be applied independently or together.
    /// </summary>
    public async Task ResizeClusterAsync(
        Guid tenantId,
        Guid mongoClusterId,
        string? storageSize,
        string? cpuRequest,
        string? cpuLimit,
        string? memoryRequest,
        string? memoryLimit,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        string? requested = string.IsNullOrWhiteSpace(storageSize) ? null : storageSize.Trim();

        if (requested is not null && !CnpgStorage.IsValidSize(requested))
        {
            throw new InvalidOperationException(
                $"'{requested}' is not a storage size. Use a Kubernetes quantity such as 400Gi or 1Ti.");
        }

        bool resourcesChanged = cpuRequest  != mongo.CpuRequest
            || cpuLimit    != mongo.CpuLimit
            || memoryRequest != mongo.MemoryRequest
            || memoryLimit   != mongo.MemoryLimit;

        Clusters.IClusterClient client = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);
        MongoStorageSnapshot? storage = await AlignStorageSizeAsync(db, mongo, client, ct);

        // ── Storage: decided before anything is written ──────────────────────────
        List<CnpgVolumeInfo> claimsToGrow = [];
        string current = mongo.StorageSize;

        if (requested is not null && CnpgStorage.ToBytes(requested) != CnpgStorage.ToBytes(current))
        {
            if (CnpgStorage.ToBytes(requested) < CnpgStorage.ToBytes(current))
            {
                throw new InvalidOperationException(
                    $"Storage can only grow: {requested} is smaller than the current {current}. Nothing was changed.");
            }

            claimsToGrow = storage?.DataVolumes.ToList() ?? [];

            if (claimsToGrow.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Could not read the data volumes of {mongo.Name} in {mongo.Namespace}, so its current "
                    + "size is unknown. Nothing was changed.");
            }

            if (storage!.AllowVolumeExpansion == false)
            {
                throw new InvalidOperationException(
                    $"Storage class '{storage.StorageClass}' does not allow volume expansion "
                    + "(allowVolumeExpansion is not true). Nothing was changed.");
            }
        }

        if (!resourcesChanged && claimsToGrow.Count == 0)
        {
            return;
        }

        // ── CPU / Memory ──────────────────────────────────────────────────────────
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation(claimsToGrow.Count == 0
            ? $"resize the CPU and memory of {mongo.Name} in {mongo.Namespace}"
            : $"resize {mongo.Name} in {mongo.Namespace}, growing its storage from {current} to {requested}");

        if (resourcesChanged)
        {
            mongo.CpuRequest    = string.IsNullOrWhiteSpace(cpuRequest)    ? null : cpuRequest.Trim();
            mongo.CpuLimit      = string.IsNullOrWhiteSpace(cpuLimit)      ? null : cpuLimit.Trim();
            mongo.MemoryRequest = string.IsNullOrWhiteSpace(memoryRequest) ? null : memoryRequest.Trim();
            mongo.MemoryLimit   = string.IsNullOrWhiteSpace(memoryLimit)   ? null : memoryLimit.Trim();
            await db.SaveChangesAsync(ct);

            // Re-apply the full manifest — the operator performs a rolling restart to
            // pick up the new resource requests/limits on the StatefulSet pod template.
            string manifest = BuildClusterManifest(mongo, ManifestDataVolumeSize(mongo, storage));
            await client.ApplyManifestAsync(manifest, ct);
        }

        // ── Storage ───────────────────────────────────────────────────────────────
        if (claimsToGrow.Count > 0)
        {
            // Patch each claim the StatefulSet owns, as listed live rather than guessed from
            // the member count. The StatefulSet's volumeClaimTemplates are immutable, so this
            // cannot go through the CRD. The kubelet expands the filesystem in place when the
            // StorageClass supports online expansion.
            string patch = MongoStorage.BuildClaimResizePatch(requested!);

            foreach (CnpgVolumeInfo claim in claimsToGrow)
            {
                await client.PatchJsonAsync("pvc", claim.PvcName, mongo.Namespace, patch, ct);
            }

            // Recorded only once every claim accepted it.
            mongo.StorageSize = requested!;
            await db.SaveChangesAsync(ct);
        }
    }

    // ──────── Backup & Restore ────────

    /// <summary>
    /// Triggers an on-demand backup by applying a Kubernetes Job that runs mongodump
    /// and uploads the gzip archive to the configured S3 bucket. The backup archive
    /// is stored at {prefix}/{backupName}.archive in the bucket.
    /// </summary>
    public async Task<MongoBackup> BackupAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        if (!mongo.StorageLinkId.HasValue)
        {
            throw new InvalidOperationException(
                "Backup storage is not configured for this cluster. Assign an S3 bucket first.");
        }

        // Generate a unique backup name with timestamp.

        string backupName = $"{mongo.Name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        // Apply a Job that runs mongodump → S3 upload. The cluster is reached first: a backup is
        // recorded only once its Job is there to make it. A record written before, by a call that
        // then failed, was never finished by anything, turned Completed after a day, and was
        // offered for a restore with no archive behind it.

        string s3SecretName = $"{mongo.Name}-s3-credentials";
        StorageLink storageLink = await db.StorageLinks.FirstAsync(s => s.Id == mongo.StorageLinkId!.Value, ct);
        Clusters.IClusterClient client = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);

        await EnsureStorageSecretsInK8sAsync(
            tenantId, storageLink, s3SecretName, mongo.Namespace, client, ct);

        // Both managed and external clusters use the same backup manifest: the Job connects
        // to {name}-svc (internal service) using the {name}-admin-password K8s Secret.
        // For external clusters the user stores their admin credentials via UpdateExternalClusterSettingsAsync,
        // which writes that same secret — no external URI required.
        string manifest = BuildBackupManifest(backupName, mongo, storageLink, s3SecretName);
        await client.ApplyManifestAsync(manifest, ct);

        // The Job is on the cluster, so there is a backup under way to record.

        MongoBackup backup = new()
        {
            Id = Guid.NewGuid(),
            MongoClusterId = mongo.Id,
            Name = backupName,
            Type = MongoBackupType.OnDemand,
            Status = MongoBackupStatus.Running
        };

        db.MongoBackups.Add(backup);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The page records every backup Job it finds on the cluster, and it may have listed
            // this one in the moment since it was applied. Then the backup is already recorded,
            // and it is running all the same: we answer with that record.
            using DataServicesDbContext reread = dbFactory.CreateDbContext();
            MongoBackup? recorded = await reread.MongoBackups.AsNoTracking()
                .FirstOrDefaultAsync(b => b.MongoClusterId == mongo.Id && b.Name == backupName, ct);

            if (recorded is null)
            {
                throw;
            }

            return recorded;
        }

        return backup;
    }

    /// <summary>
    /// Restores a MongoDB cluster from a previously taken backup. Creates a Kubernetes
    /// Job that downloads the backup archive from S3 and runs mongorestore --drop against
    /// the replica set. The sourceBackupId must refer to a completed OnDemand or Scheduled
    /// backup whose archive exists in the configured S3 bucket.
    /// </summary>
    public async Task RestoreAsync(
        Guid tenantId, Guid mongoClusterId, Guid sourceBackupId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        if (!mongo.StorageLinkId.HasValue)
        {
            throw new InvalidOperationException(
                "Restore requires backup storage configured on this cluster.");
        }

        MongoBackup sourceBackup = await db.MongoBackups
            .FirstOrDefaultAsync(b => b.Id == sourceBackupId && b.MongoClusterId == mongo.Id, ct)
            ?? throw new InvalidOperationException("Backup record not found.");

        // The restore is a Job of its own, and not a backup: it is not recorded among the
        // cluster's backups. A record of it there was never finished by anything, turned
        // Completed after a day, and was then listed and offered as a backup with no archive.
        string restoreName = $"{mongo.Name}-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        mongo.Status = MongoClusterStatus.Restoring;
        await db.SaveChangesAsync(ct);

        string s3SecretName = $"{mongo.Name}-s3-credentials";
        StorageLink storageLink = await db.StorageLinks.FirstAsync(s => s.Id == mongo.StorageLinkId!.Value, ct);

        await EnsureStorageSecretsInK8sAsync(
            tenantId, storageLink, s3SecretName, mongo.Namespace,
            await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct), ct);

        string manifest = BuildRestoreManifest(restoreName, mongo, storageLink, sourceBackup.Name, s3SecretName);
        await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Restores a database from a MongoDB Atlas cluster into a managed MongoDB cluster.
    /// Creates a Kubernetes Job with two stages: an init container runs mongodump
    /// against the Atlas connection string, then the main container runs mongorestore
    /// into the target replica set. Atlas credentials are stored as a short-lived
    /// K8s Secret that is cleaned up automatically via ttlSecondsAfterFinished.
    /// </summary>
    public async Task RestoreFromAtlasAsync(
        Guid tenantId,
        Guid mongoClusterId,
        string atlasUri,
        string sourceDatabase,
        string targetDatabase,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        if (string.IsNullOrWhiteSpace(atlasUri))
        {
            throw new ArgumentException("Atlas connection string is required.");
        }

        // Both databases are written into the Job's shell commands, inside single quotes; a name
        // that could leave them is refused before the Atlas connection string reaches the cluster.
        MongoNames.RequireSafeInScript(sourceDatabase, targetDatabase);

        string jobName = $"{mongo.Name}-atlas-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        string atlasSecretName = $"{jobName}-atlas-uri";

        // Store the Atlas URI in a short-lived K8s Secret so it is not embedded in the Job manifest.
        string atlasSecretManifest = BuildAtlasUriSecret(atlasSecretName, mongo.Namespace, atlasUri);
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("restore a MongoDB cluster from Atlas");

        await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ApplyManifestAsync(atlasSecretManifest, ct);

        string manifest = BuildAtlasRestoreManifest(
            jobName, mongo, atlasSecretName, sourceDatabase, targetDatabase);
        await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    private static string BuildAtlasUriSecret(string secretName, string ns, string atlasUri)
    {
        string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(atlasUri));
        StringBuilder sb = new();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: Secret");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {secretName}");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("type: Opaque");
        sb.AppendLine("data:");
        sb.AppendLine($"  uri: {encoded}");
        return sb.ToString();
    }

    private static string BuildAtlasRestoreManifest(
        string jobName, MongoCluster mongo,
        string atlasSecretName, string sourceDatabase, string targetDatabase)
    {
        // The dump container connects to Atlas and must use a modern image: Ubuntu 22.04 + OpenSSL 3.x
        // (mongo 7.0+). Atlas enforces TLS 1.2+ with cipher suites that older OpenSSL stacks
        // cannot negotiate, producing "remote error: tls: internal error" on the server side.
        // mongodump tools are backwards-compatible — a 7.0 client can dump any Atlas cluster version.
        const string atlasDumpImage = "mongo:7.0";

        // The restore container connects to the local in-cluster replica set, so it can match
        // the target cluster's version for maximum protocol compatibility.
        string mongoImage = MongoImage(mongo.MongoVersion);

        string targetHost = $"{mongo.Name}-svc.{mongo.Namespace}.svc.cluster.local";
        // socketTimeoutMS=0 disables per-operation socket timeouts so slow large-collection
        // writes don't cause the driver to RST the connection mid-write.
        // heartbeatFrequencyMS keeps the connection alive through NAT idle-timeout windows.
        string targetUri = $"mongodb://admin:${{MONGO_ADMIN_PASSWORD}}@{targetHost}:27017/?authSource=admin&replicaSet={mongo.Name}&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=10000";

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {jobName}");
        sb.AppendLine($"  namespace: {mongo.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {mongo.Name}");
        sb.AppendLine("    entkube.io/restore-source: atlas");
        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 0");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: dump-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: dump-from-atlas");
        sb.AppendLine($"          image: {atlasDumpImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"mongodump --uri=\\\"$ATLAS_URI\\\" --db='{sourceDatabase}' --numParallelCollections=1 --gzip --archive=/dump/dump.archive\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: ATLAS_URI");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {atlasSecretName}");
        sb.AppendLine("                  key: uri");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: dump-data");
        sb.AppendLine("              mountPath: /dump");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: restore-to-cluster");
        sb.AppendLine($"          image: {mongoImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"mongorestore --uri=\\\"{targetUri}\\\" --gzip --archive=/dump/dump.archive --nsFrom='{sourceDatabase}.*' --nsTo='{targetDatabase}.*' --drop --numInsertionWorkersPerCollection=1 --batchSize=100\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {mongo.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: dump-data");
        sb.AppendLine("              mountPath: /dump");

        return sb.ToString();
    }

    /// <summary>
    /// Creates a new MongoDB cluster from an existing backup. The new cluster is
    /// provisioned fresh (new admin credentials, RBAC, StatefulSet), then a restore
    /// Job is applied that downloads the backup archive from S3 and runs mongorestore
    /// into the new cluster's replica set.
    /// </summary>
    public async Task<MongoCluster> RestoreToNewClusterAsync(
        Guid tenantId, Guid sourceMongoClusterId, Guid sourceBackupId, string newName,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster source = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == sourceMongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Source MongoDB cluster not found.");

        if (!source.StorageLinkId.HasValue)
        {
            throw new InvalidOperationException(
                "Restore requires backup storage configured on the source cluster.");
        }

        MongoBackup sourceBackup = await db.MongoBackups
            .FirstOrDefaultAsync(b => b.Id == sourceBackupId && b.MongoClusterId == source.Id, ct)
            ?? throw new InvalidOperationException("Backup record not found.");

        StorageLink storageLink = await db.StorageLinks
            .FirstAsync(s => s.Id == source.StorageLinkId!.Value, ct);

        // The copy must hold what the source holds, and the stored size may predate the
        // source's volumes being grown.
        await AlignStorageSizeAsync(
            db, source, await ClusterFor(source.TenantId, source.KubernetesClusterId, ct), ct);

        MongoCluster newCluster = await CreateClusterAsync(
            tenantId, source.KubernetesClusterId, newName, source.Namespace,
            source.Members, source.StorageSize, source.StorageLinkId,
            source.BackupSchedule, source.RetentionDays, source.MaxBackups,
            source.MongoVersion, ct);

        string restoreName = $"{newName}-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        string s3SecretName = $"{newName}-s3-credentials";

        await EnsureStorageSecretsInK8sAsync(
            tenantId, storageLink, s3SecretName, newCluster.Namespace,
            await ClusterFor(source.TenantId, source.KubernetesClusterId, ct), ct);

        // Cross-cluster restore: download the backup from the source cluster's S3 path,
        // restore into the new cluster's service using the new cluster's admin credentials.
        string manifest = BuildCrossClusterRestoreManifest(
            restoreName, newCluster, source.Name, storageLink, sourceBackup.Name, s3SecretName);
        await (await ClusterFor(source.TenantId, source.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);

        return newCluster;
    }

    /// <summary>
    /// Restores a MongoDB backup to an external MongoDB server via a connection URI.
    /// Creates a Kubernetes Job that downloads the archive from S3 and runs mongorestore
    /// against the provided URI — useful for migrating data to an on-premise or cloud-
    /// hosted MongoDB instance without creating a new Community Operator cluster.
    /// </summary>
    public async Task RestoreToExternalAsync(
        Guid tenantId, Guid mongoClusterId, Guid sourceBackupId, string externalMongoUri,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        if (!mongo.StorageLinkId.HasValue)
        {
            throw new InvalidOperationException(
                "Restore requires backup storage configured on this cluster.");
        }

        MongoBackup sourceBackup = await db.MongoBackups
            .FirstOrDefaultAsync(b => b.Id == sourceBackupId && b.MongoClusterId == mongo.Id, ct)
            ?? throw new InvalidOperationException("Backup record not found.");

        StorageLink storageLink = await db.StorageLinks
            .FirstAsync(s => s.Id == mongo.StorageLinkId!.Value, ct);

        string restoreName = $"{mongo.Name}-ext-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        string s3SecretName = $"{mongo.Name}-s3-credentials";

        await EnsureStorageSecretsInK8sAsync(
            tenantId, storageLink, s3SecretName, mongo.Namespace,
            await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct), ct);

        string manifest = BuildExternalRestoreManifest(
            restoreName, mongo, storageLink, sourceBackup.Name, s3SecretName, externalMongoUri);
        await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    // ──────── Database Management ────────

    /// <summary>
    /// Creates a new database and user within a running MongoDB cluster.
    /// Generates a random password, runs createUser via mongosh on the primary pod,
    /// then stores the connection credentials in the vault tagged for Kubernetes sync.
    /// </summary>
    public async Task<MongoDatabase> CreateDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, string databaseName, CancellationToken ct = default)
    {
        // The name is written into a script that runs as the cluster's admin, and into the Secret
        // that delivers the credentials, so it is held to what both accept before anything else.
        MongoNames.RequireNewDatabaseName(databaseName);

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        string owner = $"{databaseName}_owner";
        string password = GeneratePassword();

        // We make sure EntKube can reach the Kubernetes cluster before writing anything down.
        // A cluster we cannot talk to stops here, with no record listing a database it never got.

        Clusters.IClusterClient cluster = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);

        // The record goes in as "Creating". A cluster's database names are unique, so it also
        // holds the name while the owner is being made, and a second create under the same
        // name is turned away instead of racing this one.

        MongoDatabase database = new()
        {
            Id = Guid.NewGuid(),
            MongoClusterId = mongo.Id,
            Name = databaseName,
            Owner = owner,
            Status = MongoDatabaseStatus.Creating
        };

        db.MongoDatabases.Add(database);
        await db.SaveChangesAsync(ct);

        // Read the cluster admin password from the vault.

        string? adminPassword = await vaultService.GetMongoClusterSecretValueAsync(
            tenantId, mongo.Id, "ADMIN_PASSWORD", ct);

        // Now the cluster's admin creates the owner, with read and write rights on the new
        // database. The script always ends normally and says in what it prints whether that
        // worked. If it ended with an error code instead, kubectl would report only
        // "kubectl failed" and MongoDB's reason would be lost.

        string script = $$"""
            try {
              db.getSiblingDB("admin").createUser({
                user: "{{owner}}",
                pwd: "{{password}}",
                roles: [{ role: "readWrite", db: "{{databaseName}}" }]
              });
              print("ENTK_SUCCESS");
            } catch(e) {
              print("ENTK_ERROR: " + e);
            }
            """;

        string createOutput;

        try
        {
            createOutput = await cluster.ExecuteMongoWithOutputAsync(
                mongo.Name, mongo.Namespace, script, ChangeIntent.Change,
                username: "admin", password: adminPassword, ct);
        }
        catch
        {
            // The command never got its answer back (kubectl could not reach the pod, say).
            // The record comes out again, so the database is not listed and a retry under the
            // same name goes through, and the person asking sees what went wrong.

            await ForgetUnmadeDatabaseAsync(db, database);
            throw;
        }

        if (!createOutput.Contains("ENTK_SUCCESS"))
        {
            // MongoDB refused the owner ("not primary", for one). The record comes out here
            // too, and the refusal goes back in MongoDB's own words.

            await ForgetUnmadeDatabaseAsync(db, database);

            throw new InvalidOperationException(
                $"MongoDB did not create the owner '{owner}': {RefusalIn(createOutput)}");
        }

        // Mark as ready.

        database.Status = MongoDatabaseStatus.Ready;
        await db.SaveChangesAsync(ct);

        // Store connection credentials in the vault, tagged for K8s sync.

        string k8sSecretName = $"{mongo.Name}-{databaseName}-credentials";

        // Community Operator creates a headless service named {name}-svc.
        // The replica set name equals the MongoDBCommunity resource name.
        string host = $"{mongo.Name}-svc.{mongo.Namespace}.svc.cluster.local";

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "HOST", host, k8sSecretName, mongo.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "PORT", "27017", k8sSecretName, mongo.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "DATABASE", databaseName, k8sSecretName, mongo.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "USERNAME", owner, k8sSecretName, mongo.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "PASSWORD", password, k8sSecretName, mongo.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "CONNECTION_STRING",
            $"mongodb://{owner}:{password}@{host}:27017/{databaseName}?replicaSet={mongo.Name}&authSource=admin&authMechanism=SCRAM-SHA-256",
            k8sSecretName, mongo.Namespace, ct);

        return database;
    }

    /// <summary>
    /// A database the cluster did not make is taken out of the records again, so it is not
    /// listed and its name is free for the retry. The removal is not cancelled along with the
    /// request that failed: a cancelled create must not leave its record behind either.
    /// </summary>
    private static async Task ForgetUnmadeDatabaseAsync(DataServicesDbContext db, MongoDatabase database)
    {
        db.MongoDatabases.Remove(database);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// What MongoDB said when it refused, taken from what a script printed. mongosh prints its
    /// prompt ("orders [direct: secondary] test>") before the script's own lines, so we keep only
    /// what comes after the script's "ENTK_ERROR:" marker. When the script printed no marker at
    /// all, we don't hand back the raw output, because it might echo the script and the
    /// password in it. We just say that MongoDB confirmed nothing.
    /// </summary>
    private static string RefusalIn(string output)
    {
        const string marker = "ENTK_ERROR:";
        int at = output.IndexOf(marker, StringComparison.Ordinal);

        if (at < 0)
        {
            return "it confirmed nothing.";
        }

        string afterMarker = output[(at + marker.Length)..];
        int lineEnd = afterMarker.IndexOf('\n');
        string refusal = lineEnd < 0 ? afterMarker : afterMarker[..lineEnd];

        return refusal.Trim();
    }

    /// <summary>
    /// Deletes a database from a MongoDB cluster by dropping its owner, the user the application
    /// logs in as. Only once MongoDB confirms the owner is gone do we remove the record and its
    /// credentials from the vault. If MongoDB keeps the owner, the database is kept as well.
    /// </summary>
    public async Task DeleteDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        MongoDatabase database = await db.MongoDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.MongoClusterId == mongo.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        // Drop the user from MongoDB. We don't drop the database itself because
        // MongoDB doesn't require explicit database creation — it exists implicitly.
        // The owner goes into the script between quotes; one that could leave them is refused
        // here, before the script and before the record is removed.

        MongoNames.RequireSafeInScript(database.Owner);

        string? adminPassword = await vaultService.GetMongoClusterSecretValueAsync(
            tenantId, mongo.Id, "ADMIN_PASSWORD", ct);

        // The script reports in what it prints whether the owner is gone, and always ends normally,
        // so kubectl keeps the output and we can read it. An owner MongoDB no longer has
        // ("UserNotFound") counts as dropped. Then a delete that dropped the owner but failed
        // before removing the record can be finished by asking again.

        string script = $$"""
            try {
              db.getSiblingDB("admin").dropUser("{{database.Owner}}");
              print("ENTK_SUCCESS");
            } catch(e) {
              if (e.codeName === "UserNotFound") {
                print("ENTK_SUCCESS");
              } else {
                print("ENTK_ERROR: " + e);
              }
            }
            """;

        // If the command never gets its answer back, it throws. Then nothing below runs, and the
        // record and credentials stay for a retry.

        string dropOutput = await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct)).ExecuteMongoWithOutputAsync(
            mongo.Name, mongo.Namespace, script, ChangeIntent.Change,
            username: "admin", password: adminPassword, ct);

        if (!dropOutput.Contains("ENTK_SUCCESS"))
        {
            // MongoDB kept the owner, so it can still log in. The record and its credentials stay
            // too, and the refusal goes back in MongoDB's own words.

            throw new InvalidOperationException(
                $"MongoDB did not drop the owner '{database.Owner}', so the database was kept: {RefusalIn(dropOutput)}");
        }

        // Remove vault secrets.

        await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);

        // Remove the database record.

        db.MongoDatabases.Remove(database);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Removes a database from EntKube without running any MongoDB commands.
    /// Use when the cluster is external and the database should only be untracked,
    /// not actually dropped from the server.
    /// </summary>
    public async Task UnregisterDatabaseAsync(Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        MongoDatabase database = await db.MongoDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.MongoClusterId == mongo.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        await DeleteDatabaseSecretsAsync(tenantId, database.Id, ct);

        db.MongoDatabases.Remove(database);
        await db.SaveChangesAsync(ct);
    }

    // ──────── Database Migration ────────

    /// <summary>
    /// Migrates a single database from one managed MongoDB cluster to another by running a
    /// two-container Kubernetes Job on the source cluster's K8s environment.
    /// The init container dumps the source database via mongodump --db, the main container
    /// restores it to the target cluster with mongorestore --db.
    ///
    /// The Job reaches both clusters by their in-cluster service names, so both must be on the
    /// same Kubernetes cluster; a target on another one is refused. They may be in different
    /// namespaces: the Job is handed the target's admin password in a Secret of its own.
    /// </summary>
    public async Task MigrateDatabaseAsync(
        Guid tenantId,
        Guid sourceClusterId,
        Guid sourceDatabaseId,
        Guid targetClusterId,
        string targetDatabaseName,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster source = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == sourceClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Source MongoDB cluster not found.");

        MongoDatabase sourceDb = await db.MongoDatabases
            .FirstOrDefaultAsync(d => d.Id == sourceDatabaseId && d.MongoClusterId == sourceClusterId, ct)
            ?? throw new InvalidOperationException("Source database not found.");

        MongoCluster target = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == targetClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Target MongoDB cluster not found.");

        if (string.IsNullOrWhiteSpace(targetDatabaseName))
            targetDatabaseName = sourceDb.Name;

        // Both names are written between single quotes in the Job's shell commands, which run
        // with both clusters' admin passwords; one that could leave its quotes is refused here.
        targetDatabaseName = targetDatabaseName.Trim();
        MongoNames.RequireSafeInScript(sourceDb.Name, targetDatabaseName);

        // The Job will load into the target as the target's admin, so before anything runs we
        // make sure the target can be reached from the Job at all, and fetch its admin password.

        string targetPassword = await RequireMigrationTargetPasswordAsync(source, target, ct);

        string jobName = $"{sourceDb.Name}-to-{target.Name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        string manifest = BuildMigrateDatabaseManifest(jobName, source, sourceDb.Name, target, targetDatabaseName);

        // Run the Job on the source cluster's K8s so the source service is always reachable.
        await StartMigrationJobAsync(source, jobName, manifest, targetPassword, ct);
    }

    /// <summary>
    /// A migration Job runs beside the source and loads into the target as the target's admin.
    /// It finds the target by its in-cluster service name, which resolves only inside the target's
    /// own Kubernetes cluster, so a target on another one cannot be reached and is refused. The
    /// target's admin password is read where it lives, in the target's namespace: the Job, in the
    /// source's namespace, cannot read a Secret from there.
    /// </summary>
    private async Task<string> RequireMigrationTargetPasswordAsync(MongoCluster source, MongoCluster target, CancellationToken ct)
    {
        if (target.KubernetesClusterId != source.KubernetesClusterId)
        {
            throw new InvalidOperationException(
                $"{target.Name} runs on another Kubernetes cluster than {source.Name}. The migration reaches the target " +
                "by its in-cluster address, which only works on one Kubernetes cluster. Back up the data and restore " +
                $"the backup into {target.Name} instead.");
        }

        string secretName = $"{target.Name}-admin-password";
        string? password = await (await ClusterFor(target.TenantId, target.KubernetesClusterId, ct))
            .GetSecretValueAsync(secretName, "password", target.Namespace, ct);

        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                $"The admin password of {target.Name} was not found: the Secret '{secretName}' in the namespace " +
                $"'{target.Namespace}' is missing or empty.");
        }

        return password;
    }

    /// <summary>
    /// Starts a migration Job in the source's namespace and hands it the target's admin password in
    /// a Secret named after the Job, beside it. The Secret is owned by the Job, so Kubernetes removes
    /// it when the Job is removed (a day after it finishes); that is why the Job comes first, and the
    /// Secret moments later, before the Job's last container (the only one that reads it) starts.
    /// </summary>
    private async Task StartMigrationJobAsync(
        MongoCluster source, string jobName, string jobManifest, string targetPassword, CancellationToken ct)
    {
        Clusters.IClusterClient cluster = await ClusterFor(source.TenantId, source.KubernetesClusterId, ct);
        await cluster.ApplyManifestAsync(jobManifest, ct);

        try
        {
            using System.Text.Json.JsonDocument job = System.Text.Json.JsonDocument.Parse(
                await cluster.GetJsonAsync($"job.batch/{jobName}", source.Namespace, "", ct));
            string uid = job.RootElement.GetProperty("metadata").GetProperty("uid").GetString()
                ?? throw new InvalidOperationException($"The Job {jobName} has no uid.");

            await cluster.ApplyManifestAsync(BuildMigrationTargetPasswordSecret(jobName, source.Namespace, uid, targetPassword), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without its Secret the Job would wait forever for it, so we take it back, and the
            // person sees why the migration did not start. If even that fails, they are told
            // which Job is left waiting, so they can delete it themselves.

            try
            {
                await cluster.DeleteManifestAsync("job", jobName, source.Namespace, ct);
            }
            catch (Exception cleanup) when (cleanup is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"The migration could not be started ({ex.Message}), and its Job {jobName} in the namespace " +
                    $"'{source.Namespace}' could not be removed ({cleanup.Message}). Delete that Job before trying again.", ex);
            }

            throw;
        }
    }

    /// <summary>The migration Job's own copy of the target's admin password, owned by the Job.</summary>
    private static string BuildMigrationTargetPasswordSecret(string jobName, string ns, string jobUid, string password)
    {
        StringBuilder sb = new();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: Secret");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {MigrationTargetSecretName(jobName)}");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("  ownerReferences:");
        sb.AppendLine("    - apiVersion: batch/v1");
        sb.AppendLine("      kind: Job");
        sb.AppendLine($"      name: {jobName}");
        sb.AppendLine($"      uid: {jobUid}");
        sb.AppendLine("type: Opaque");
        sb.AppendLine("data:");
        sb.AppendLine($"  password: {Convert.ToBase64String(Encoding.UTF8.GetBytes(password))}");
        return sb.ToString();
    }

    private static string MigrationTargetSecretName(string jobName) => $"{jobName}-target";

    private static string BuildMigrateDatabaseManifest(
        string jobName, MongoCluster source, string sourceDbName,
        MongoCluster target, string targetDbName)
    {
        string sourceImage = MongoImage(source.MongoVersion);
        string targetImage = MongoImage(target.MongoVersion);

        string sourceHost = $"{source.Name}-svc.{source.Namespace}.svc.cluster.local";
        string sourceUri  = $"mongodb://admin:${{SOURCE_ADMIN_PASSWORD}}@{sourceHost}:27017/?authSource=admin&replicaSet={source.Name}&readPreference=secondaryPreferred&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=5000&serverSelectionTimeoutMS=60000";

        string targetHost = $"{target.Name}-svc.{target.Namespace}.svc.cluster.local";
        string targetUri  = $"mongodb://admin:${{TARGET_ADMIN_PASSWORD}}@{targetHost}:27017/?authSource=admin&replicaSet={target.Name}&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=5000&serverSelectionTimeoutMS=60000";

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {jobName}");
        sb.AppendLine($"  namespace: {source.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {source.Name}");
        sb.AppendLine($"    entkube.io/db-migration-target: {target.Name}");
        // Wait for the source to be ready — pings every 10 s until mongosh succeeds.
        // Catches the case where the cluster is still settling after a rolling upgrade.
        string sourceWaitUri = $"mongodb://admin:${{SOURCE_ADMIN_PASSWORD}}@{sourceHost}:27017/?authSource=admin&replicaSet={source.Name}&connectTimeoutMS=10000&serverSelectionTimeoutMS=15000";

        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 2");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: backup-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: wait-for-source");
        sb.AppendLine($"          image: {sourceImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"until mongosh \\\"{sourceWaitUri}\\\" --username admin --password \\\"${{SOURCE_ADMIN_PASSWORD}}\\\" --authenticationDatabase admin --eval 'db.adminCommand({{ping:1}})' --quiet; do echo 'waiting for source...'; sleep 10; done\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: SOURCE_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {source.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("        - name: dump-source-db");
        sb.AppendLine($"          image: {sourceImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"mongodump --uri=\\\"{sourceUri}\\\" --db='{sourceDbName}' --numParallelCollections=1 --gzip --archive=/backup/dump.archive\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: SOURCE_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {source.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: restore-target-db");
        sb.AppendLine($"          image: {targetImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"mongorestore --uri=\\\"{targetUri}\\\" --db='{targetDbName}' --gzip --archive=/backup/dump.archive --drop --nsFrom='{sourceDbName}.*' --nsTo='{targetDbName}.*'\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: TARGET_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {MigrationTargetSecretName(jobName)}");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        return sb.ToString();
    }

    // ──────── Database Credentials ────────

    /// <summary>
    /// Returns the decrypted connection credentials for a MongoDB database from the vault.
    /// Keys: HOST, PORT, DATABASE, USERNAME, PASSWORD, CONNECTION_STRING.
    /// </summary>
    public async Task<Dictionary<string, string>> GetDatabaseCredentialsAsync(
        Guid tenantId, Guid databaseId, CancellationToken ct = default)
    {
        List<VaultSecret> secrets = await vaultService.GetMongoDatabaseSecretsAsync(tenantId, databaseId, ct);

        Dictionary<string, string> credentials = [];
        foreach (VaultSecret secret in secrets)
        {
            string? value = await vaultService.GetSecretValueByIdAsync(tenantId, secret.Id, ct);
            if (value is not null)
                credentials[secret.Name] = value;
        }
        return credentials;
    }

    /// <summary>
    /// Pushes the database's stored credentials to Kubernetes as a Secret in the cluster
    /// namespace. Creates or updates {cluster}-{database}-credentials in the cluster's
    /// namespace so applications can mount it as env vars.
    /// </summary>
    public async Task SyncDatabaseCredentialsToK8sAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        MongoDatabase database = await db.MongoDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.MongoClusterId == mongo.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        Dictionary<string, string> credentials = await GetDatabaseCredentialsAsync(tenantId, databaseId, ct);
        if (credentials.Count == 0)
            throw new InvalidOperationException("No credentials found in the vault for this database.");

        string secretName = $"{mongo.Name}-{database.Name}-credentials";
        Clusters.IClusterClient client = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: Secret");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {secretName}");
        sb.AppendLine($"  namespace: {mongo.Namespace}");
        sb.AppendLine("type: Opaque");
        sb.AppendLine("stringData:");
        foreach (KeyValuePair<string, string> kv in credentials)
            sb.AppendLine($"  {kv.Key}: \"{kv.Value.Replace("\"", "\\\"")}\"");

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("sync MongoDB database credentials");

        await client.ApplyManifestAsync(sb.ToString(), ct);

        // Mark vault secrets as synced.
        List<VaultSecret> vaultSecrets = await vaultService.GetMongoDatabaseSecretsAsync(tenantId, databaseId, ct);
        foreach (VaultSecret secret in vaultSecrets)
            await vaultService.ConfigureKubernetesSyncAsync(tenantId, secret.Id, true, secretName, mongo.Namespace, ct);

        // Propagate to every app deployment bound to this database.
        List<DatabaseBinding> bindings = await db.DatabaseBindings
            .Include(b => b.AppDeployment)
                .ThenInclude(d => d.Cluster)
            .Where(b => b.MongoDatabaseId == databaseId && b.SyncEnabled)
            .ToListAsync(ct);

        foreach (DatabaseBinding binding in bindings)
        {
            // A binding has no tenant of its own; the one this method was called for owns the
            // database being bound, and the app deployment is in the same tenant by construction.
            Clusters.IClusterClient bindingCluster =
                await ClusterFor(tenantId, binding.AppDeployment.ClusterId, ct);
            string ns = binding.AppDeployment.Namespace;

            await bindingCluster.EnsureNamespaceAsync(ns, ct);

            // Named keys, not a whole Secret: a binding may share the app's own Secret on
            // purpose, and an apply deletes whatever the object's shared last-applied
            // annotation named. See IKubernetesClientFactory.MergeSecretKeysAsync.
            //
            // This also drops the hand-rolled YAML quoting the manifest needed — a credential
            // containing a quote was escaped by hand here, and the patch is JSON-encoded.
            await EntKube.Web.Services.Clusters.SharedSecretKeys.WriteAsync(
                bindingCluster, binding.KubernetesSecretName, ns,
                EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Database,
                credentials.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
                summary: $"Sync Mongo credentials into '{binding.KubernetesSecretName}' in {ns}",
                ct: ct);

            binding.LastSyncedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Gives a MongoDB database's owner, the user the application logs in as, a new password, and
    /// delivers it everywhere the old one was.
    ///
    /// <para>The password is changed in place on the owner that is there, so the owner keeps its
    /// login and every role it has until the moment the new password takes over. Dropping the
    /// owner and creating it again, as this once did, left the application with no login at all
    /// when the create failed, and lost any role given to the owner since.</para>
    /// </summary>
    public async Task RotateDatabasePasswordAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        MongoDatabase database = await db.MongoDatabases
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.MongoClusterId == mongo.Id, ct)
            ?? throw new InvalidOperationException("Database not found.");

        // Both names go into the script between quotes; a stored one that could leave them is
        // refused before anything is sent.
        MongoNames.RequireSafeInScript(database.Name, database.Owner);

        string? adminPassword = await vaultService.GetMongoClusterSecretValueAsync(
            tenantId, mongo.Id, "ADMIN_PASSWORD", ct)
            ?? throw new InvalidOperationException("Admin password not found in vault.");

        string newPassword = GeneratePassword();

        // The owner lives in admin. If it is there, only its password changes. If it is not (an
        // owner dropped by hand), it is made, with what a new database's owner gets.
        //
        // Older EntKube versions made the owner in the database itself. That copy goes, but only
        // after the owner in admin has the new password, so there is never a moment with neither.
        //
        // The script reports in what it prints and always ends normally, so kubectl keeps the
        // output and a refusal comes back in MongoDB's own words.
        string script = $$"""
            try {
              const admin = db.getSiblingDB("admin");
              if (admin.getUser("{{database.Owner}}") === null) {
                admin.createUser({
                  user: "{{database.Owner}}",
                  pwd: "{{newPassword}}",
                  roles: [{ role: "readWrite", db: "{{database.Name}}" }]
                });
              } else {
                admin.updateUser("{{database.Owner}}", { pwd: "{{newPassword}}" });
              }
              try { db.getSiblingDB("{{database.Name}}").dropUser("{{database.Owner}}"); } catch(e) {}
              print("ENTK_SUCCESS");
            } catch(e) {
              print("ENTK_ERROR: " + e);
            }
            """;

        // If the command never gets its answer back, it throws, and the vault keeps the old
        // password, which is still the one MongoDB has unless the change landed unseen.
        string rotateOutput = await (await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct))
            .ExecuteMongoWithOutputAsync(
                mongo.Name, mongo.Namespace, script, ChangeIntent.Change,
                username: "admin", password: adminPassword, ct: ct);

        if (!rotateOutput.Contains("ENTK_SUCCESS"))
        {
            // MongoDB kept the old password, so the vault keeps it too.
            throw new InvalidOperationException(
                $"MongoDB did not change the password of '{database.Owner}', so the old one still works: {RefusalIn(rotateOutput)}");
        }

        // MongoDB now has the new password. The vault gets it next, whatever happens after.
        string host = $"{mongo.Name}-svc.{mongo.Namespace}.svc.cluster.local";
        string connectionString =
            $"mongodb://{database.Owner}:{newPassword}@{host}:27017/{database.Name}?authSource=admin&replicaSet={mongo.Name}&authMechanism=SCRAM-SHA-256";
        string k8sSecretName = $"{mongo.Name}-{database.Name}-credentials";

        await StoreDatabaseSecretAsync(tenantId, database.Id, "PASSWORD", newPassword, k8sSecretName, mongo.Namespace, ct);
        await StoreDatabaseSecretAsync(tenantId, database.Id, "CONNECTION_STRING", connectionString, k8sSecretName, mongo.Namespace, ct);

        // Then it goes where the old one was: the Secret in the cluster's namespace and the Secret
        // of every bound deployment. Until it does, those hold a password that no longer logs in,
        // so a failure here says so and how to finish.
        try
        {
            await SyncDatabaseCredentialsToK8sAsync(tenantId, mongoClusterId, databaseId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The password of '{database.Owner}' was changed and stored, but delivering it failed ({ex.Message}), "
                + "so applications still hold the old one; sync the credentials again to deliver it.", ex);
        }
    }

    // ──────── Queries ────────

    /// <summary>
    /// Gets all managed MongoDB clusters for a tenant, including their databases.
    /// </summary>
    public async Task<List<MongoCluster>> GetClustersAsync(Guid tenantId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.MongoClusters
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
    /// Registers an existing MongoDB cluster that was deployed outside EntKube.
    /// Creates a MongoCluster record pointing to the live resource without applying
    /// any manifest. The cluster must already be running on the target K8s cluster.
    /// </summary>
    public async Task<MongoCluster> RegisterExistingClusterAsync(
        Guid tenantId,
        Guid kubernetesClusterId,
        string name,
        string ns,
        string? externalUri = null,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongoCluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            KubernetesClusterId = kubernetesClusterId,
            Name = name,
            Namespace = ns,
            MongoVersion = "unknown",
            Members = 1,
            StorageSize = "unknown",
            Status = MongoClusterStatus.Running,
            IsExternal = true,
            ExternalUri = string.IsNullOrWhiteSpace(externalUri) ? null : externalUri.Trim()
        };

        db.MongoClusters.Add(mongoCluster);
        await db.SaveChangesAsync(ct);

        return mongoCluster;
    }

    /// <summary>
    /// Updates connection settings for an external MongoDB cluster. If adminPassword is
    /// provided, it is stored as the {name}-admin-password K8s Secret on the cluster so
    /// backup and migration Jobs can authenticate exactly like managed clusters — no
    /// external URI needed. The internal service endpoint ({name}-svc) is used automatically.
    /// </summary>
    public async Task UpdateExternalClusterSettingsAsync(
        Guid tenantId, Guid mongoClusterId,
        string? adminPassword,
        Guid? storageLinkId,
        string? backupSchedule,
        int retentionDays,
        int maxBackups,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId && c.IsExternal, ct)
            ?? throw new InvalidOperationException("External MongoDB cluster not found.");

        mongo.StorageLinkId = storageLinkId;
        mongo.BackupSchedule = string.IsNullOrWhiteSpace(backupSchedule) ? null : backupSchedule.Trim();
        mongo.RetentionDays = retentionDays > 0 ? retentionDays : 30;
        mongo.MaxBackups = maxBackups > 0 ? maxBackups : 20;

        await db.SaveChangesAsync(ct);

        Clusters.IClusterClient client = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);

        // Store the admin password as a K8s Secret so Jobs can reference it by name,
        // exactly like managed clusters. Password is never persisted in EntKube's database.
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable operation = gate.BeginOperation("update an external MongoDB cluster's settings");

        if (!string.IsNullOrWhiteSpace(adminPassword))
        {
            string adminSecretManifest = BuildAdminSecretManifest(mongo.Name, mongo.Namespace, adminPassword.Trim());
            await client.ApplyManifestAsync(adminSecretManifest, ct);
        }

        // Set up the scheduled backup CronJob if a schedule and storage link are configured.
        // Uses the same manifest as managed clusters — the admin secret makes it identical.
        if (!string.IsNullOrEmpty(mongo.BackupSchedule) && storageLinkId.HasValue)
        {
            StorageLink storageLink = await db.StorageLinks.FirstAsync(s => s.Id == storageLinkId.Value, ct);
            mongo.StorageLink = storageLink;

            string s3SecretName = $"{mongo.Name}-s3-credentials";
            await EnsureStorageSecretsInK8sAsync(
                tenantId, storageLink, s3SecretName, mongo.Namespace,
                await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct), ct);

            string cronManifest = BuildScheduledBackupCronJobManifest(mongo, storageLink, s3SecretName);
            await client.ApplyManifestAsync(cronManifest, ct);
        }
    }

    /// <summary>
    /// Registers an existing database in an external MongoDB cluster without executing
    /// any MongoDB commands. Creates a tracking record so the database appears in EntKube.
    /// Use for databases that already exist in the external cluster.
    /// </summary>
    public async Task<MongoDatabase> RegisterExternalDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, string databaseName, string owner,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId && c.IsExternal, ct)
            ?? throw new InvalidOperationException("External MongoDB cluster not found.");

        // Nothing runs on the server now, but rotation and delete will later write both names into
        // scripts, so a name that could leave its quotes is refused when it is registered.
        string storedOwner = string.IsNullOrWhiteSpace(owner) ? databaseName : owner.Trim();
        MongoNames.RequireSafeInScript(databaseName, storedOwner);

        bool exists = await db.Set<MongoDatabase>()
            .AnyAsync(d => d.MongoClusterId == mongoClusterId
                && d.Name == databaseName, ct);

        if (exists)
            throw new InvalidOperationException($"Database '{databaseName}' is already tracked on this cluster.");

        MongoDatabase database = new()
        {
            Id = Guid.NewGuid(),
            MongoClusterId = mongo.Id,
            Name = databaseName,
            Owner = storedOwner,
            Status = MongoDatabaseStatus.Ready
        };

        db.Set<MongoDatabase>().Add(database);
        await db.SaveChangesAsync(ct);

        return database;
    }

    /// <summary>
    /// Discovers databases on a MongoDB cluster (managed or external) by executing a
    /// listDatabases command against the primary pod via kubectl exec. Reads the admin
    /// password from the {name}-admin-password K8s Secret. Any databases not yet tracked
    /// in EntKube are added automatically. System databases (admin, local, config) are
    /// skipped. Fails silently if the pod is unreachable or credentials are missing.
    /// </summary>
    public async Task<string> SyncLiveDatabasesAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster? cluster = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct);

        if (cluster is null) return string.Empty;

        Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);

        // Read admin password from K8s Secret — same secret that backup Jobs use.
        string? adminPw = await client.GetSecretValueAsync(
            $"{cluster.Name}-admin-password", "password", cluster.Namespace, ct);

        // Prefix each name with ENTK_DB: so we can pick out exactly our output lines
        // and ignore all mongosh REPL echoes, banners, and warnings.
        const string script = "db.adminCommand({listDatabases:1}).databases.filter(d=>!['admin','local','config'].includes(d.name)).forEach(d=>print('ENTK_DB:'+d.name));";

        string output;
        // Hard timeout: if mongosh hangs (auth prompt, slow pod, etc.) we must not
        // block the cluster detail page. 12 seconds is generous for a local exec.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));

        output = await client.ExecuteMongoWithOutputAsync(
            cluster.Name, cluster.Namespace, script, ChangeIntent.Read,
            username: string.IsNullOrEmpty(adminPw) ? null : "admin",
            password: adminPw,
            ct: timeout.Token);

        // Re-query existing names right before inserting — PersistDiscoveredMetadataAsync
        // may have added rows from spec.users in a separate context after we loaded above.
        List<MongoDatabase> existing = await db.Set<MongoDatabase>()
            .Where(d => d.MongoClusterId == cluster.Id)
            .ToListAsync(ct);

        // Remove any records whose names were inserted as garbage from earlier buggy
        // mongosh output parsing (e.g. "]" from the echoed array closing bracket).
        bool changed = false;
        foreach (MongoDatabase bad in existing.Where(d => !IsValidMongoDbName(d.Name)))
        {
            db.Set<MongoDatabase>().Remove(bad);
            changed = true;
        }

        HashSet<string> existingNames = existing
            .Where(d => IsValidMongoDbName(d.Name))
            .Select(d => d.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The REPL prompt is written to the same stdout stream as print(), so ENTK_DB:name
        // may appear mid-line (e.g. "test> ENTK_DB:kp test>"). Search the whole output
        // for every occurrence of the prefix instead of matching line-starts.
        const string prefix = "ENTK_DB:";
        int searchFrom = 0;
        while (true)
        {
            int idx = output.IndexOf(prefix, searchFrom, StringComparison.Ordinal);
            if (idx < 0) break;

            int nameStart = idx + prefix.Length;
            int nameEnd = output.IndexOfAny([' ', '\r', '\n', '\t'], nameStart);
            string dbName = (nameEnd < 0 ? output[nameStart..] : output[nameStart..nameEnd]).Trim();
            searchFrom = nameEnd < 0 ? output.Length : nameEnd;

            if (string.IsNullOrEmpty(dbName) || existingNames.Contains(dbName))
                continue;

            if (!IsValidMongoDbName(dbName))
                continue;

            db.Set<MongoDatabase>().Add(new MongoDatabase
            {
                Id = Guid.NewGuid(),
                MongoClusterId = cluster.Id,
                Name = dbName,
                Owner = dbName,
                Status = MongoDatabaseStatus.Ready
            });
            existingNames.Add(dbName);
            changed = true;
        }

        if (changed)
            await db.SaveChangesAsync(ct);

        return output;
    }

    /// <summary>
    /// Migrates data from an external MongoDB cluster to a managed (Community Operator) cluster.
    /// The Job runs on the source cluster's K8s environment so both the source and target
    /// are reachable via their internal service endpoints; both must be on the same Kubernetes
    /// cluster, and a target on another one is refused.
    ///
    /// The dump authenticates with the {source.Name}-admin-password K8s Secret beside the source
    /// (store the source admin credentials via UpdateExternalClusterSettingsAsync before
    /// migrating); the restore with the target's admin password, handed to the Job in a Secret
    /// of its own.
    /// </summary>
    public async Task MigrateFromExternalToManagedAsync(
        Guid tenantId, Guid sourceMongoClusterId, Guid targetMongoClusterId,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster source = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == sourceMongoClusterId && c.TenantId == tenantId && c.IsExternal, ct)
            ?? throw new InvalidOperationException("Source external MongoDB cluster not found.");

        // Verify the admin secret exists on the source cluster.
        string? adminPw = await (await ClusterFor(source.TenantId, source.KubernetesClusterId, ct)).GetSecretValueAsync(
            $"{source.Name}-admin-password", "password", source.Namespace,
             ct);

        if (string.IsNullOrEmpty(adminPw))
            throw new InvalidOperationException(
                $"Admin credentials not found. Create the '{source.Name}-admin-password' K8s Secret " +
                "by saving an admin password via the cluster settings.");

        MongoCluster target = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == targetMongoClusterId && c.TenantId == tenantId && !c.IsExternal, ct)
            ?? throw new InvalidOperationException("Target managed MongoDB cluster not found.");

        // As for one database: the target must be reachable from the Job, and the Job is handed
        // the target's admin password beside it.

        string targetPassword = await RequireMigrationTargetPasswordAsync(source, target, ct);

        string jobName = $"{source.Name}-to-{target.Name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        // The Job runs on the source cluster's K8s environment.
        string manifest = BuildMigrateFromExternalManifest(jobName, source, target);
        await StartMigrationJobAsync(source, jobName, manifest, targetPassword, ct);
    }

    /// <summary>
    /// Gets the live detail for a Percona MongoDB cluster including pod status.
    /// Queries the PerconaServerMongoDB CRD status and lists pods.
    /// </summary>
    public async Task<MongoClusterDetail?> GetClusterDetailAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster? cluster = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .Include(c => c.Databases)
            .Include(c => c.Backups.OrderByDescending(b => b.StartedAt).Take(20))
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return null;
        }

        MongoClusterDetail detail = new()
        {
            Cluster = cluster,
            Phase = "Querying...",
            Backups = cluster.Backups.OrderByDescending(b => b.StartedAt).ToList()
        };

        bool clusterReachable = false;
        string podsJsonForReconcile = string.Empty;

        try
        {
            // Query the MongoDBCommunity CRD status.
            string clusterJson = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
                $"mongodbcommunity.mongodbcommunity.mongodb.com/{cluster.Name}",
                cluster.Namespace, ct: ct);

            ParseClusterStatus(clusterJson, detail);

            await ReadAndRecordLiveStorageAsync(cluster, detail, clusterJson, ct);

            // Persist discovered version and databases back to the DB so the cluster
            // header shows the correct version and db count without re-querying K8s.
            await PersistDiscoveredMetadataAsync(cluster, detail, ct);

            // Query all pods in the namespace and filter by StatefulSet naming convention
            // ({name}-N). Label-selector-based queries are unreliable across Community
            // Operator versions (some use `app`, some use `app.kubernetes.io/name`).
            string podsJson = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
                "pods", cluster.Namespace, ct: ct);

            detail.Pods = ParsePodList(podsJson, cluster.Name);
            podsJsonForReconcile = podsJson; // reuse below for backup status reconciliation

            // Reconcile DB status now that we have live K8s phase information.
            await ReconcileMongoClusterStatusAsync(cluster, detail, ct);

            clusterReachable = true;
        }
        catch (Exception)
        {
            detail.Phase = "Unable to reach cluster";
        }

        // Supplement CRD-based discovery with a live listDatabases call via kubectl exec.
        // Runs for both managed and external clusters so databases restored directly via
        // mongorestore (bypassing spec.users) are picked up automatically.
        // Must never throw — any failure here would kill the detail view loaded above.
        try
        {
            string rawOutput = await SyncLiveDatabasesAsync(cluster.TenantId, cluster.Id, ct);

            // Reload databases so the detail reflects any newly synced ones.
            using DataServicesDbContext refreshDb = dbFactory.CreateDbContext();
            cluster.Databases = await refreshDb.Set<MongoDatabase>()
                .Where(d => d.MongoClusterId == cluster.Id)
                .ToListAsync(ct);

            // Surface raw output when no databases found so the operator can diagnose
            // mongosh connectivity or auth issues without reading container logs.
            if (cluster.Databases.Count == 0)
                detail.SyncError = $"No databases found. Raw mongosh output: {rawOutput.Trim()}";
        }
        catch (Exception ex)
        {
            detail.SyncError = ex.InnerException?.Message ?? ex.Message;
        }

        // Fetch backup job status independently — has its own try/catch so a cluster-query
        // failure above does not prevent backup status from being updated.
        // Scan K8s Jobs for completed backup jobs so scheduled backups appear in the UI
        // even when they were not triggered through EntKube.
        List<MongoBackup> k8sBackups = await FetchMongoBackupsFromK8sAsync(cluster, ct);
        if (k8sBackups.Count > 0)
            detail.Backups = k8sBackups;

        await PersistMongoBackupsAsync(cluster.Id, k8sBackups, ct);

        // When K8s is reachable, reconcile Running backups using live pod/job data.
        if (clusterReachable)
            await ReconcileRunningBackupsFromK8sAsync(cluster, podsJsonForReconcile, ct);

        // Always run the stale check regardless of K8s reachability.
        // A backup still Running after 25 h is certainly finished (TTL is 24 h).
        await MarkStaleRunningBackupsAsync(cluster.Id, ct);

        // Remove completed backup records that have aged past the retention window.
        await PruneExpiredBackupsAsync(cluster, ct);

        // Always reload from DB after persisting so backup objects carry real GUIDs.
        // K8s-fetched records have Id=Guid.Empty; DB records are what restore methods need.
        using DataServicesDbContext backupsDb = dbFactory.CreateDbContext();
        DateTime retentionCutoff = DateTime.UtcNow.AddDays(-cluster.RetentionDays);
        List<MongoBackup> dbBackups = await backupsDb.MongoBackups
            .Where(b => b.MongoClusterId == cluster.Id
                && (b.Status == MongoBackupStatus.Running || b.StartedAt >= retentionCutoff))
            .OrderByDescending(b => b.StartedAt)
            .Take(20)
            .ToListAsync(ct);

        if (dbBackups.Count > 0)
            detail.Backups = dbBackups;

        return detail;
    }

    private async Task ReconcileMongoClusterStatusAsync(
        MongoCluster cluster, MongoClusterDetail detail, CancellationToken ct)
    {
        MongoClusterStatus? newStatus = DetermineMongoStatusFromPhase(
            detail.Phase, detail.ReadyMembers, cluster.Members, cluster.Status);

        if (newStatus is null || newStatus == cluster.Status)
            return;

        try
        {
            using DataServicesDbContext db = dbFactory.CreateDbContext();
            MongoCluster? tracked = await db.MongoClusters.FindAsync([cluster.Id], ct);
            if (tracked is not null && tracked.Status != newStatus.Value)
            {
                tracked.Status = newStatus.Value;
                await db.SaveChangesAsync(ct);
                cluster.Status = newStatus.Value;
            }
        }
        catch { }
    }

    private static MongoClusterStatus? DetermineMongoStatusFromPhase(
        string phase, int readyMembers, int expectedMembers, MongoClusterStatus currentStatus)
    {
        string lower = phase.ToLowerInvariant();

        if (lower == "running" && readyMembers >= expectedMembers)
        {
            if (currentStatus is MongoClusterStatus.Creating
                or MongoClusterStatus.Upgrading
                or MongoClusterStatus.Restoring
                or MongoClusterStatus.Failed)
            {
                return MongoClusterStatus.Running;
            }
        }

        if (lower == "failed")
        {
            if (currentStatus is not MongoClusterStatus.Failed and not MongoClusterStatus.Deleting)
                return MongoClusterStatus.Failed;
        }

        return null;
    }

    /// <summary>
    /// The page's view of the backups: the newest twenty inside the retention window, or none
    /// when the cluster cannot be read, since the page also shows what the database recorded.
    /// </summary>
    private async Task<List<MongoBackup>> FetchMongoBackupsFromK8sAsync(
        MongoCluster cluster, CancellationToken ct)
    {
        try
        {
            List<MongoBackup> result = await ListBackupJobsAsync(cluster, ct);

            DateTime cutoff = DateTime.UtcNow.AddDays(-cluster.RetentionDays);
            return [.. result
                .Where(b => b.Status == MongoBackupStatus.Running || b.StartedAt >= cutoff)
                .OrderByDescending(b => b.StartedAt)
                .Take(20)];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Every backup Job of the cluster on Kubernetes, scheduled and on demand, whatever its age.
    /// A cluster that cannot be read throws, so a caller acting on the list never mistakes an
    /// unreadable cluster for one without backups.
    /// </summary>
    private async Task<List<MongoBackup>> ListBackupJobsAsync(
        MongoCluster cluster, CancellationToken ct)
    {
        // Query all jobs in the namespace — label filter is avoided because CronJob-spawned
        // jobs may not carry the entkube.io/mongo-cluster label if the CronJob was deployed
        // before that label was added to the jobTemplate. We identify our jobs by label OR
        // by ownerReference pointing to this cluster's scheduled-backup CronJob.
        string jobsJson = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "jobs", cluster.Namespace, ct: ct);

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(jobsJson);
        System.Text.Json.JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("items", out System.Text.Json.JsonElement items))
            return [];

        string scheduledCronJobName = $"{cluster.Name}-scheduled-backup";
        List<MongoBackup> result = [];

        foreach (System.Text.Json.JsonElement item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("metadata", out System.Text.Json.JsonElement meta))
                continue;

            string? name = meta.TryGetProperty("name", out System.Text.Json.JsonElement nameEl)
                ? nameEl.GetString() : null;
            if (string.IsNullOrEmpty(name))
                continue;

            bool hasClusterLabel = false;
            bool isScheduled = false;

            if (meta.TryGetProperty("labels", out System.Text.Json.JsonElement labels))
            {
                // Skip restore and s3-prune jobs.
                if (labels.TryGetProperty("entkube.io/restore-source", out _)
                    || labels.TryGetProperty("entkube.io/restore-type", out _)
                    || (labels.TryGetProperty("entkube.io/job-type", out System.Text.Json.JsonElement jobTypeEl)
                        && jobTypeEl.GetString() == "s3-prune"))
                    continue;

                if (labels.TryGetProperty("entkube.io/mongo-cluster", out System.Text.Json.JsonElement clusterLabel)
                    && clusterLabel.GetString() == cluster.Name)
                    hasClusterLabel = true;
            }

            // Check ownerReferences: jobs from our scheduled CronJob belong to this cluster
            // even when the label is absent (older CronJob deployments).
            if (meta.TryGetProperty("ownerReferences", out System.Text.Json.JsonElement owners)
                && owners.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (System.Text.Json.JsonElement owner in owners.EnumerateArray())
                {
                    bool isCronJob = owner.TryGetProperty("kind", out System.Text.Json.JsonElement kindEl)
                        && kindEl.GetString() == "CronJob";
                    bool isOurCronJob = owner.TryGetProperty("name", out System.Text.Json.JsonElement ownerNameEl)
                        && ownerNameEl.GetString() == scheduledCronJobName;

                    if (isCronJob)
                    {
                        isScheduled = true;
                        if (isOurCronJob)
                            hasClusterLabel = true; // treat as belonging to this cluster
                        break;
                    }
                }
            }

            // Skip jobs that don't belong to this cluster.
            if (!hasClusterLabel)
                continue;

            MongoBackupStatus status = MongoBackupStatus.Running;
            DateTime? startedAt = null;
            DateTime? completedAt = null;

            if (item.TryGetProperty("status", out System.Text.Json.JsonElement jobStatus))
            {
                if (jobStatus.TryGetProperty("startTime", out System.Text.Json.JsonElement startEl)
                    && DateTime.TryParse(startEl.GetString(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsedStart))
                    startedAt = parsedStart;

                if (jobStatus.TryGetProperty("completionTime", out System.Text.Json.JsonElement doneEl)
                    && DateTime.TryParse(doneEl.GetString(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsedDone))
                    completedAt = parsedDone;

                if (jobStatus.TryGetProperty("succeeded", out System.Text.Json.JsonElement succEl)
                    && succEl.TryGetInt32(out int succeededCount) && succeededCount > 0)
                    status = MongoBackupStatus.Completed;
                else if (jobStatus.TryGetProperty("failed", out System.Text.Json.JsonElement failEl)
                    && failEl.TryGetInt32(out int failedCount) && failedCount > 0)
                    status = MongoBackupStatus.Failed;
                else if (completedAt.HasValue)
                {
                    // completionTime is set but succeeded/failed counts not yet visible —
                    // check conditions array for a definitive Complete or Failed signal.
                    if (jobStatus.TryGetProperty("conditions", out System.Text.Json.JsonElement conds)
                        && conds.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (System.Text.Json.JsonElement cond in conds.EnumerateArray())
                        {
                            bool isTrue = cond.TryGetProperty("status", out System.Text.Json.JsonElement condStatus)
                                && condStatus.GetString() == "True";
                            if (!isTrue) continue;
                            if (cond.TryGetProperty("type", out System.Text.Json.JsonElement condType))
                            {
                                string? t = condType.GetString();
                                if (t == "Complete") { status = MongoBackupStatus.Completed; break; }
                                if (t == "Failed") { status = MongoBackupStatus.Failed; break; }
                            }
                        }
                    }
                    // If still undecided but completionTime is set, treat as completed.
                    if (status == MongoBackupStatus.Running)
                        status = MongoBackupStatus.Completed;
                }
            }

            result.Add(new MongoBackup
            {
                Id = Guid.Empty,
                MongoClusterId = cluster.Id,
                Name = name,
                Type = isScheduled ? MongoBackupType.Scheduled : MongoBackupType.OnDemand,
                Status = status,
                StartedAt = startedAt ?? DateTime.UtcNow,
                CompletedAt = completedAt
            });
        }

        return result;
    }

    private async Task PersistMongoBackupsAsync(
        Guid mongoClusterId, List<MongoBackup> k8sBackups, CancellationToken ct)
    {
        if (k8sBackups.Count == 0)
            return;

        foreach (MongoBackup k8s in k8sBackups)
        {
            if (k8s.Id != Guid.Empty)
                continue;

            try
            {
                using DataServicesDbContext db = dbFactory.CreateDbContext();
                MongoBackup? existing = await db.MongoBackups
                    .FirstOrDefaultAsync(
                        b => b.MongoClusterId == mongoClusterId && b.Name == k8s.Name, ct);

                if (existing is null)
                {
                    db.MongoBackups.Add(new MongoBackup
                    {
                        Id = Guid.NewGuid(),
                        MongoClusterId = mongoClusterId,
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
                    if (k8s.Status != MongoBackupStatus.Running)
                        existing.CompletedAt = k8s.CompletedAt ?? DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Marks DB backup records still Running after 25 h as Completed.
    /// Runs unconditionally (even when K8s is unreachable) because a backup that has been
    /// Running for more than the job TTL (86400 s = 24 h) is certainly done.
    /// </summary>
    private async Task MarkStaleRunningBackupsAsync(Guid mongoClusterId, CancellationToken ct)
    {
        try
        {
            using DataServicesDbContext db = dbFactory.CreateDbContext();
            DateTime threshold = DateTime.UtcNow.AddHours(-25);

            List<MongoBackup> stale = await db.MongoBackups
                .Where(b => b.MongoClusterId == mongoClusterId
                    && b.Status == MongoBackupStatus.Running
                    && b.StartedAt < threshold)
                .ToListAsync(ct);

            if (stale.Count == 0)
                return;

            foreach (MongoBackup backup in stale)
            {
                backup.Status = MongoBackupStatus.Completed;
                backup.CompletedAt ??= backup.StartedAt.AddHours(1);
            }

            await db.SaveChangesAsync(ct);
        }
        catch { }
    }

    /// <summary>
    /// Removes completed/failed backup records older than RetentionDays from both the DB and S3.
    /// Fires a K8s Job to delete the S3 archives first, then removes the DB rows.
    /// Running backups are never pruned. Safe to call on every detail page load — no-ops when
    /// nothing has expired.
    /// </summary>
    private async Task PruneExpiredBackupsAsync(MongoCluster cluster, CancellationToken ct)
    {
        try
        {
            using DataServicesDbContext db = dbFactory.CreateDbContext();
            DateTime cutoff = DateTime.UtcNow.AddDays(-cluster.RetentionDays);

            List<MongoBackup> expired = await db.MongoBackups
                .Where(b => b.MongoClusterId == cluster.Id
                    && b.Status != MongoBackupStatus.Running
                    && b.StartedAt < cutoff)
                .ToListAsync(ct);

            if (expired.Count == 0)
                return;

            // Delete the S3 archives for each expired backup before removing DB records.
            if (cluster.StorageLink is not null)
            {
                string s3SecretName = $"{cluster.Name}-s3-credentials";
                string deleteCommands = string.Join(" && ", expired.Select(b =>
                    $"aws s3 rm \"s3://{cluster.StorageLink.BucketName}/{cluster.Name}/{b.Name}.archive\" --endpoint-url \"{cluster.StorageLink.Endpoint}\" || true"));

                string jobName = $"{cluster.Name}-s3-prune-{DateTime.UtcNow:yyyyMMddHHmmss}";
                string jobManifest = BuildS3PruneJobManifest(jobName, cluster, s3SecretName, deleteCommands);

                try
                {
                    await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(jobManifest, ct);
                }
                catch { }
            }

            db.MongoBackups.RemoveRange(expired);
            await db.SaveChangesAsync(ct);
        }
        catch { }
    }

    private static string BuildS3PruneJobManifest(
        string jobName, MongoCluster cluster, string s3SecretName, string deleteCommands)
    {
        StringBuilder sb = new();
        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {jobName}");
        sb.AppendLine($"  namespace: {cluster.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {cluster.Name}");
        sb.AppendLine("    entkube.io/job-type: s3-prune");
        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 0");
        sb.AppendLine("  ttlSecondsAfterFinished: 300");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: s3-prune");
        sb.AppendLine("          image: amazon/aws-cli");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"{deleteCommands}\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: ACCESS_KEY");
        sb.AppendLine("            - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: SECRET_KEY");
        sb.AppendLine("            - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"              value: \"{cluster.StorageLink!.Region ?? "us-east-1"}\"");
        return sb.ToString();
    }

    /// <summary>
    /// Reconciles DB backup records still marked Running using two sources:
    /// 1. The already-fetched pods JSON — K8s automatically labels job pods with
    ///    "batch.kubernetes.io/job-name" so we can read pod phase without a separate
    ///    jobs query and without any special RBAC for the jobs resource.
    /// 2. A fallback all-jobs kubectl query for any backup not resolved via pods.
    /// Only called when K8s is reachable so we don't falsely update during outages.
    /// </summary>
    private async Task ReconcileRunningBackupsFromK8sAsync(
        MongoCluster cluster, string podsJson, CancellationToken ct)
    {
        try
        {
            using DataServicesDbContext db = dbFactory.CreateDbContext();

            List<MongoBackup> running = await db.MongoBackups
                .Where(b => b.MongoClusterId == cluster.Id && b.Status == MongoBackupStatus.Running)
                .ToListAsync(ct);

            if (running.Count == 0)
                return;

            HashSet<string> runningNames = running
                .Select(b => b.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // ── Source 1: pod phases from the already-fetched pods JSON ──
            // K8s labels every job pod with batch.kubernetes.io/job-name (1.21+) or job-name (older).
            // Fallback: match by pod name prefix ({job-name}-{hash}) for distributions that omit labels.
            Dictionary<string, string> podPhaseByJobName = []; // job-name → best phase

            if (!string.IsNullOrEmpty(podsJson))
            {
                try
                {
                    using System.Text.Json.JsonDocument podsDoc = System.Text.Json.JsonDocument.Parse(podsJson);
                    if (podsDoc.RootElement.TryGetProperty("items", out System.Text.Json.JsonElement podItems))
                    {
                        foreach (System.Text.Json.JsonElement pod in podItems.EnumerateArray())
                        {
                            if (!pod.TryGetProperty("metadata", out System.Text.Json.JsonElement podMeta)) continue;

                            string? phase = null;
                            if (pod.TryGetProperty("status", out System.Text.Json.JsonElement podStatus)
                                && podStatus.TryGetProperty("phase", out System.Text.Json.JsonElement phaseEl))
                                phase = phaseEl.GetString();
                            if (phase is null) continue;

                            string? jobName = null;

                            // Primary: label-based lookup (K8s 1.21+ and older variants).
                            if (podMeta.TryGetProperty("labels", out System.Text.Json.JsonElement podLabels))
                            {
                                if (podLabels.TryGetProperty("batch.kubernetes.io/job-name", out System.Text.Json.JsonElement jn))
                                    jobName = jn.GetString();
                                else if (podLabels.TryGetProperty("job-name", out System.Text.Json.JsonElement jn2))
                                    jobName = jn2.GetString();
                            }

                            // Fallback: name-prefix matching — pod names are "{job-name}-{5-char-hash}".
                            if (string.IsNullOrEmpty(jobName)
                                && podMeta.TryGetProperty("name", out System.Text.Json.JsonElement podNameEl))
                            {
                                string? podName = podNameEl.GetString();
                                if (!string.IsNullOrEmpty(podName))
                                {
                                    foreach (string candidate in runningNames)
                                    {
                                        if (podName.StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase))
                                        {
                                            jobName = candidate;
                                            break;
                                        }
                                    }
                                }
                            }

                            if (string.IsNullOrEmpty(jobName)) continue;

                            // Keep the "best" phase: Succeeded > Failed > anything else.
                            if (!podPhaseByJobName.TryGetValue(jobName, out string? bestSoFar)
                                || bestSoFar == "Running"
                                || (bestSoFar != "Succeeded" && phase == "Succeeded"))
                            {
                                podPhaseByJobName[jobName] = phase;
                            }
                        }
                    }
                }
                catch { }
            }

            // ── Source 2: all-jobs query as fallback (no label filter) ──
            Dictionary<string, (bool Succeeded, bool Failed, DateTime? CompletionTime)> k8sJobs = [];
            try
            {
                string allJobsJson = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
                    "jobs", cluster.Namespace, ct: ct);

                using System.Text.Json.JsonDocument jobsDoc = System.Text.Json.JsonDocument.Parse(allJobsJson);
                if (jobsDoc.RootElement.TryGetProperty("items", out System.Text.Json.JsonElement jobItems))
                {
                    foreach (System.Text.Json.JsonElement item in jobItems.EnumerateArray())
                    {
                        if (!item.TryGetProperty("metadata", out System.Text.Json.JsonElement meta)) continue;
                        if (!meta.TryGetProperty("name", out System.Text.Json.JsonElement nameEl)) continue;
                        string? name = nameEl.GetString();
                        if (string.IsNullOrEmpty(name)) continue;

                        bool succeeded = false, failed = false;
                        DateTime? completionTime = null;

                        if (item.TryGetProperty("status", out System.Text.Json.JsonElement jobStatus))
                        {
                            succeeded = jobStatus.TryGetProperty("succeeded", out System.Text.Json.JsonElement s)
                                && s.TryGetInt32(out int sv) && sv > 0;
                            failed = jobStatus.TryGetProperty("failed", out System.Text.Json.JsonElement f)
                                && f.TryGetInt32(out int fv) && fv > 0;
                            if (jobStatus.TryGetProperty("completionTime", out System.Text.Json.JsonElement ct2)
                                && DateTime.TryParse(ct2.GetString(), null,
                                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime ct3))
                                completionTime = ct3;
                        }

                        k8sJobs[name] = (succeeded, failed, completionTime);
                    }
                }
            }
            catch { } // jobs RBAC unavailable or other error — pods source above takes over

            bool changed = false;

            foreach (MongoBackup backup in running)
            {
                // Check pod phase first (most reliable, no extra kubectl call).
                if (podPhaseByJobName.TryGetValue(backup.Name, out string? podPhase))
                {
                    if (podPhase == "Succeeded")
                    {
                        backup.Status = MongoBackupStatus.Completed;
                        backup.CompletedAt ??= DateTime.UtcNow;
                        changed = true;
                        continue;
                    }
                    if (podPhase == "Failed")
                    {
                        backup.Status = MongoBackupStatus.Failed;
                        changed = true;
                        continue;
                    }
                    // Pod still Running → leave as Running
                    continue;
                }

                // Fall back to jobs query result.
                if (k8sJobs.TryGetValue(backup.Name, out var js))
                {
                    if (js.Succeeded || js.CompletionTime.HasValue)
                    {
                        backup.Status = MongoBackupStatus.Completed;
                        backup.CompletedAt ??= js.CompletionTime ?? DateTime.UtcNow;
                        changed = true;
                    }
                    else if (js.Failed)
                    {
                        backup.Status = MongoBackupStatus.Failed;
                        changed = true;
                    }
                    // else genuinely still active → leave as Running
                    continue;
                }

                // Job gone from K8s (TTL-deleted) but not yet old enough for stale check →
                // MarkStaleRunningBackupsAsync handles this unconditionally after this method.
            }

            if (changed)
                await db.SaveChangesAsync(ct);
        }
        catch { }
    }

    // ──────── Private Helpers ────────

    /// <summary>
    /// Returns the Docker Hub image tag for a given MongoDB version string.
    /// Uses major.minor only (e.g. "8.0") because Docker Hub carries minor-stream
    /// tags reliably, but not every X.Y.Z patch tag that the Percona operator accepts.
    /// Falls back to "mongo:8.0" for unknown/empty versions.
    /// </summary>
    private static string MongoImage(string version)
    {
        if (string.IsNullOrEmpty(version) || version == "unknown")
            return "mongo:8.0";

        string[] parts = version.Split('.');
        return parts.Length >= 2
            ? $"mongo:{parts[0]}.{parts[1]}"
            : $"mongo:{version}";
    }

    /// <summary>
    /// Ensures the S3 storage credentials are available as a Kubernetes Secret
    /// in the target namespace so backup Jobs can access the bucket.
    /// </summary>
    private async Task EnsureStorageSecretsInK8sAsync(
        Guid tenantId, StorageLink storageLink, string secretName, string ns,
        Clusters.IClusterClient client, CancellationToken ct)
    {
        List<VaultSecret> secrets = await vaultService.GetStorageLinkSecretsAsync(tenantId, storageLink.Id, ct);

        foreach (VaultSecret secret in secrets)
        {
            if (secret.Name == "ACCESS_KEY" || secret.Name == "SECRET_KEY")
            {
                await vaultService.ConfigureKubernetesSyncAsync(tenantId, secret.Id, true, secretName, ns, ct);
            }
        }

        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, storageLink.Id, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, storageLink.Id, "SECRET_KEY", ct);

        if (accessKey is null || secretKey is null)
        {
            throw new InvalidOperationException(
                "S3 credentials (ACCESS_KEY and SECRET_KEY) are missing from the storage link vault. " +
                "Add them via the Storage tab before creating a backup-enabled cluster.");
        }

        string accessKeyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(accessKey));
        string secretKeyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secretKey));

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: Secret");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {secretName}");
        sb.AppendLine($"  namespace: {ns}");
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
        await vaultService.SetMongoDatabaseSecretAsync(
            tenantId, databaseId, name, value, k8sSecretName, k8sNamespace, ct);
    }

    /// <summary>
    /// Removes all vault secrets associated with a MongoDB database.
    ///
    /// <para>Delegated to <c>VaultService</c>, which owns that table. Both of these read it
    /// directly and filtered on the owning id alone, with <b>no tenant in scope at all</b> — so a
    /// database or cluster id from another tenant deleted that tenant's secrets, the cluster's
    /// admin password among them.</para>
    /// </summary>
    private async Task DeleteDatabaseSecretsAsync(Guid tenantId, Guid databaseId, CancellationToken ct)
        => await vaultService.DeleteMongoDatabaseSecretsAsync(tenantId, databaseId, ct);

    /// <summary>Removes all vault secrets scoped to a managed MongoDB cluster.</summary>
    private async Task DeleteClusterSecretsAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct)
        => await vaultService.DeleteMongoClusterSecretsAsync(tenantId, mongoClusterId, ct);

    // ──────── Admin Credentials ────────

    /// <summary>
    /// Reads the MongoDB admin password from the Kubernetes secret created by the
    /// Community Operator ({name}-admin-password) and stores it in the vault so
    /// EntKube can use it for database operations without re-reading from K8s each time.
    /// </summary>
    public async Task FetchAdminPasswordAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster mongo = await db.MongoClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("MongoDB cluster not found.");

        string secretName = $"{mongo.Name}-admin-password";
        Clusters.IClusterClient client = await ClusterFor(mongo.TenantId, mongo.KubernetesClusterId, ct);

        string? password = await client.GetSecretValueAsync(
            secretName, "password", mongo.Namespace, ct);

        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(
                $"Could not read the MongoDB admin secret '{secretName}' in namespace '{mongo.Namespace}'. " +
                "Ensure the cluster is running and the kubeconfig has read access to Secrets.");
        }

        await vaultService.InitializeVaultAsync(tenantId, ct);
        await vaultService.SetMongoClusterSecretAsync(
            tenantId, mongoClusterId, "ADMIN_PASSWORD", password,
            secretName, mongo.Namespace, ct);
    }

    // ──────── DatabaseBinding management ────────

    /// <summary>
    /// Creates a binding between a MongoDB database and an app deployment. Call
    /// SyncDatabaseCredentialsToK8sAsync afterwards to push credentials to the app namespace.
    /// </summary>
    /// <param name="tenantId">
    /// Whose deployment and whose database — both are checked. A binding is a pairing: scoping
    /// one end still lets the other cross, and the binding is what syncs the database credentials
    /// into the application's namespace. ⚠️ This wrote with no validation at all, so there was no
    /// lookup here to be missing a predicate.
    /// </param>
    public async Task<DatabaseBinding> AddMongoDatabaseBindingAsync(
        Guid tenantId, Guid appDeploymentId, Guid mongoDatabaseId, string kubernetesSecretName,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        bool databaseIsTenants = await db.MongoDatabases
            .AnyAsync(d => d.Id == mongoDatabaseId && d.MongoCluster.TenantId == tenantId, ct);

        if (!databaseIsTenants)
        {
            throw new InvalidOperationException(
                "Database not found, or it does not belong to this tenant.");
        }

        if (await delivery.GetDeploymentAsync(tenantId, appDeploymentId, ct) is null)
        {
            throw new InvalidOperationException(
                "Deployment not found, or it does not belong to this tenant.");
        }

        DatabaseBinding binding = new()
        {
            Id = Guid.NewGuid(),
            AppDeploymentId = appDeploymentId,
            MongoDatabaseId = mongoDatabaseId,
            KubernetesSecretName = kubernetesSecretName
        };

        db.DatabaseBindings.Add(binding);
        await db.SaveChangesAsync(ct);
        return binding;
    }

    /// <summary>
    /// Generates a secure random password for database users.
    /// </summary>
    private static string GeneratePassword()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes).Replace("+", "x").Replace("/", "y")[..32];
    }

    // ──────── Manifest Builders ────────

    /// <summary>
    /// Builds a multi-document manifest that creates the ServiceAccount, Role, and
    /// RoleBinding required by the MongoDB agent running inside each pod.
    ///
    /// The Community Operator provisions these resources only in its own installation
    /// namespace. When the MongoDB cluster lives in a different namespace the agent's
    /// readiness probe panics with "secrets forbidden" because the ServiceAccount has
    /// no permissions there. Applying these three resources fixes that.
    ///
    /// Permissions mirror the mongodb-database Role in the operator's Helm chart:
    ///   - secrets: get  (agent reads the mongodb-config automation-config secret)
    ///   - pods: get, patch, delete  (agent manages pod lifecycle during elections)
    /// </summary>
    private static string BuildServiceAccountManifest(string ns)
    {
        StringBuilder sb = new();

        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: ServiceAccount");
        sb.AppendLine("metadata:");
        sb.AppendLine("  name: mongodb-database");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("---");
        sb.AppendLine("apiVersion: rbac.authorization.k8s.io/v1");
        sb.AppendLine("kind: Role");
        sb.AppendLine("metadata:");
        sb.AppendLine("  name: mongodb-database");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("rules:");
        sb.AppendLine("  - apiGroups: [\"\"]");
        sb.AppendLine("    resources: [\"secrets\"]");
        sb.AppendLine("    verbs: [\"get\"]");
        sb.AppendLine("  - apiGroups: [\"\"]");
        sb.AppendLine("    resources: [\"pods\"]");
        sb.AppendLine("    verbs: [\"get\", \"patch\", \"delete\"]");
        sb.AppendLine("---");
        sb.AppendLine("apiVersion: rbac.authorization.k8s.io/v1");
        sb.AppendLine("kind: RoleBinding");
        sb.AppendLine("metadata:");
        sb.AppendLine("  name: mongodb-database");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("subjects:");
        sb.AppendLine("  - kind: ServiceAccount");
        sb.AppendLine("    name: mongodb-database");
        sb.AppendLine($"    namespace: {ns}");
        sb.AppendLine("roleRef:");
        sb.AppendLine("  kind: Role");
        sb.AppendLine("  name: mongodb-database");
        sb.AppendLine("  apiGroup: rbac.authorization.k8s.io");

        return sb.ToString();
    }

    /// <summary>
    /// Builds the K8s Secret manifest that holds the MongoDB admin password.
    /// Must be applied before the MongoDBCommunity CRD — the operator reads this
    /// Secret during startup to configure SCRAM credentials.
    /// </summary>
    private static bool IsValidMongoDbName(string name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= 63
        && name.IndexOfAny([' ', '/', '\\', '.', '"', '$', '*', '<', '>', ':', '|', '?', '[', ']', '\'']) < 0;

    private static string BuildAdminSecretManifest(string name, string ns, string password)
    {
        StringBuilder sb = new();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("kind: Secret");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {name}-admin-password");
        sb.AppendLine($"  namespace: {ns}");
        sb.AppendLine("type: Opaque");
        sb.AppendLine("stringData:");
        sb.AppendLine($"  password: \"{password}\"");
        return sb.ToString();
    }

    /// <summary>
    /// Builds the MongoDBCommunity CRD manifest. Defines an admin user referencing the
    /// pre-existing {name}-admin-password Secret so the operator can configure SCRAM
    /// authentication and create the StatefulSet.
    /// </summary>
    /// <param name="dataVolumeSize">The claim template size; see <see cref="ManifestDataVolumeSize"/>.
    /// Only a cluster being created has no StatefulSet yet and takes the stored size.</param>
    private static string BuildClusterManifest(MongoCluster mongo, string? dataVolumeSize = null)
    {
        // Community Operator requires a full X.Y.Z version; coerce X.Y → X.Y.0.
        string version = mongo.MongoVersion.Count(c => c == '.') < 2
            ? mongo.MongoVersion + ".0"
            : mongo.MongoVersion;

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: mongodbcommunity.mongodb.com/v1");
        sb.AppendLine("kind: MongoDBCommunity");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {mongo.Name}");
        sb.AppendLine($"  namespace: {mongo.Namespace}");
        sb.AppendLine("spec:");
        sb.AppendLine($"  members: {mongo.Members}");
        sb.AppendLine("  type: ReplicaSet");
        sb.AppendLine($"  version: \"{version}\"");
        sb.AppendLine("  security:");
        sb.AppendLine("    authentication:");
        sb.AppendLine("      modes: [\"SCRAM\"]");
        sb.AppendLine("  users:");
        sb.AppendLine("    - name: admin");
        sb.AppendLine("      db: admin");
        sb.AppendLine("      passwordSecretRef:");
        sb.AppendLine($"        name: {mongo.Name}-admin-password");
        sb.AppendLine($"      scramCredentialsSecretName: {mongo.Name}-scram");
        sb.AppendLine("      roles:");
        sb.AppendLine("        - name: clusterAdmin");
        sb.AppendLine("          db: admin");
        sb.AppendLine("        - name: userAdminAnyDatabase");
        sb.AppendLine("          db: admin");
        sb.AppendLine("        - name: readWriteAnyDatabase");
        sb.AppendLine("          db: admin");
        sb.AppendLine("        - name: dbAdminAnyDatabase");
        sb.AppendLine("          db: admin");
        sb.AppendLine("  statefulSet:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      template:");
        sb.AppendLine("        spec:");

        // Spread replica members across nodes so they don't all land on one node
        // (the operator sets no anti-affinity by default). Preferred, so it won't
        // block scheduling when there are fewer nodes than members. The community
        // operator labels each member pod app=<name>-svc.
        sb.AppendLine("          affinity:");
        sb.AppendLine("            podAntiAffinity:");
        sb.AppendLine("              preferredDuringSchedulingIgnoredDuringExecution:");
        sb.AppendLine("                - weight: 100");
        sb.AppendLine("                  podAffinityTerm:");
        sb.AppendLine("                    topologyKey: kubernetes.io/hostname");
        sb.AppendLine("                    labelSelector:");
        sb.AppendLine("                      matchLabels:");
        sb.AppendLine($"                        app: {mongo.Name}-svc");

        // Effective requests. Kubernetes defaults a container's request to its limit
        // when only a limit is set, so a limit-only spec reserves the full limit on a
        // node — over-booking it. Fall back to a modest request so the limit stays a
        // ceiling, not a reservation. (Mongo limits are DB-sized, so these floors fit.)
        string? cpuReq = !string.IsNullOrWhiteSpace(mongo.CpuRequest) ? mongo.CpuRequest
            : !string.IsNullOrWhiteSpace(mongo.CpuLimit) ? "100m" : null;
        string? memReq = !string.IsNullOrWhiteSpace(mongo.MemoryRequest) ? mongo.MemoryRequest
            : !string.IsNullOrWhiteSpace(mongo.MemoryLimit) ? "256Mi" : null;
        bool hasLimits = !string.IsNullOrWhiteSpace(mongo.CpuLimit)
            || !string.IsNullOrWhiteSpace(mongo.MemoryLimit);

        if (cpuReq is not null || memReq is not null || hasLimits)
        {
            sb.AppendLine("          containers:");
            sb.AppendLine("            - name: mongod");
            sb.AppendLine("              resources:");

            if (cpuReq is not null || memReq is not null)
            {
                sb.AppendLine("                requests:");
                if (cpuReq is not null)
                    sb.AppendLine($"                  cpu: \"{cpuReq}\"");
                if (memReq is not null)
                    sb.AppendLine($"                  memory: \"{memReq}\"");
            }

            if (hasLimits)
            {
                sb.AppendLine("                limits:");
                if (!string.IsNullOrWhiteSpace(mongo.CpuLimit))
                    sb.AppendLine($"                  cpu: \"{mongo.CpuLimit}\"");
                if (!string.IsNullOrWhiteSpace(mongo.MemoryLimit))
                    sb.AppendLine($"                  memory: \"{mongo.MemoryLimit}\"");
            }
        }

        sb.AppendLine("      volumeClaimTemplates:");
        sb.AppendLine("        - metadata:");
        sb.AppendLine("            name: data-volume");
        sb.AppendLine("          spec:");
        sb.AppendLine("            accessModes: [\"ReadWriteOnce\"]");
        sb.AppendLine("            resources:");
        sb.AppendLine("              requests:");
        sb.AppendLine($"                storage: {dataVolumeSize ?? mongo.StorageSize}");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a Kubernetes Job manifest that runs mongodump and uploads the gzip
    /// archive to S3. Uses a two-stage approach: an init container runs mongodump
    /// (authenticating via the admin Secret) into a shared emptyDir volume, then the
    /// main container uploads via aws-cli. Archive stored at {bucket}/{name}/{backupName}.archive.
    /// </summary>
    private static string BuildBackupManifest(
        string backupName, MongoCluster mongo, StorageLink storageLink, string s3SecretName)
    {
        string host = $"{mongo.Name}-svc.{mongo.Namespace}.svc.cluster.local";
        // readPreference=secondaryPreferred: mongodump reads from a secondary when available,
        // so a rolling primary restart (e.g. during an upgrade) doesn't kill the backup job.
        string mongoUri = $"mongodb://admin:${{MONGO_ADMIN_PASSWORD}}@{host}:27017/?authSource=admin&replicaSet={mongo.Name}&readPreference=secondaryPreferred&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=5000&serverSelectionTimeoutMS=60000";
        string s3Path = $"s3://{storageLink.BucketName}/{mongo.Name}/{backupName}.archive";

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {backupName}");
        sb.AppendLine($"  namespace: {mongo.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {mongo.Name}");
        sb.AppendLine($"    entkube.io/backup-type: on-demand");
        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 0");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: backup-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: dump");
        sb.AppendLine($"          image: {MongoImage(mongo.MongoVersion)}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"mongodump --uri=\\\"{mongoUri}\\\" --numParallelCollections=1 --gzip --archive=/backup/dump.archive\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {mongo.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: upload");
        sb.AppendLine("          image: amazon/aws-cli");
        sb.AppendLine("          command: [\"aws\", \"s3\", \"cp\", \"/backup/dump.archive\",");
        sb.AppendLine($"            \"{s3Path}\", \"--endpoint-url\", \"{storageLink.Endpoint}\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: ACCESS_KEY");
        sb.AppendLine("            - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: SECRET_KEY");
        sb.AppendLine("            - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"              value: \"{storageLink.Region ?? "us-east-1"}\"");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a Kubernetes Job manifest that downloads a backup archive from S3 and
    /// runs mongorestore --drop. The init container fetches the archive via aws-cli,
    /// then the main container runs mongorestore (authenticated via the admin Secret).
    /// </summary>
    private static string BuildRestoreManifest(
        string restoreName, MongoCluster mongo, StorageLink storageLink,
        string sourceBackupName, string s3SecretName)
    {
        string host = $"{mongo.Name}-svc.{mongo.Namespace}.svc.cluster.local";
        string mongoUri = $"mongodb://admin:${{MONGO_ADMIN_PASSWORD}}@{host}:27017/?authSource=admin&replicaSet={mongo.Name}&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=10000";
        string mongoshUri = $"mongodb://{host}:27017/?replicaSet={mongo.Name}";
        string s3Path = $"s3://{storageLink.BucketName}/{mongo.Name}/{sourceBackupName}.archive";

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {restoreName}");
        sb.AppendLine($"  namespace: {mongo.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {mongo.Name}");
        sb.AppendLine($"    entkube.io/restore-source: {sourceBackupName}");
        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 0");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: backup-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: download");
        sb.AppendLine("          image: amazon/aws-cli");
        sb.AppendLine("          command: [\"aws\", \"s3\", \"cp\",");
        sb.AppendLine($"            \"{s3Path}\", \"/backup/dump.archive\", \"--endpoint-url\", \"{storageLink.Endpoint}\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: ACCESS_KEY");
        sb.AppendLine("            - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: SECRET_KEY");
        sb.AppendLine("            - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"              value: \"{storageLink.Region ?? "us-east-1"}\"");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        sb.AppendLine("        - name: wait-for-mongo");
        sb.AppendLine($"          image: {MongoImage(mongo.MongoVersion)}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"until mongosh \\\"{mongoshUri}\\\" --username admin --password \\\"${{MONGO_ADMIN_PASSWORD}}\\\" --authenticationDatabase admin --eval 'db.adminCommand({{ping:1}})' --quiet; do echo 'waiting for MongoDB...'; sleep 5; done\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {mongo.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: restore");
        sb.AppendLine($"          image: {MongoImage(mongo.MongoVersion)}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        // The admin database is left out: the dump holds every user with the password it had that day,
        // and --drop would replace the users on the server it lands on with those. The logins are
        // EntKube's (its records and the vault) or that server's own, never the backup's.
        sb.AppendLine($"          args: [\"mongorestore --uri=\\\"{mongoUri}\\\" --gzip --archive=/backup/dump.archive --drop --nsExclude='admin.*' --numInsertionWorkersPerCollection=1 --batchSize=100\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {mongo.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a restore Job that downloads a backup from the SOURCE cluster's S3 path
    /// and restores it into the TARGET cluster's service. Used for "restore to new cluster"
    /// where the source and target are different clusters.
    /// </summary>
    private static string BuildCrossClusterRestoreManifest(
        string restoreName, MongoCluster targetCluster, string sourceClusterName,
        StorageLink storageLink, string sourceBackupName, string s3SecretName)
    {
        string host = $"{targetCluster.Name}-svc.{targetCluster.Namespace}.svc.cluster.local";
        string mongoUri = $"mongodb://admin:${{MONGO_ADMIN_PASSWORD}}@{host}:27017/?authSource=admin&replicaSet={targetCluster.Name}&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=10000";
        string mongoshUri = $"mongodb://{host}:27017/?replicaSet={targetCluster.Name}";
        string s3Path = $"s3://{storageLink.BucketName}/{sourceClusterName}/{sourceBackupName}.archive";

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {restoreName}");
        sb.AppendLine($"  namespace: {targetCluster.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {targetCluster.Name}");
        sb.AppendLine($"    entkube.io/restore-source: {sourceBackupName}");
        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 2");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: backup-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: download");
        sb.AppendLine("          image: amazon/aws-cli");
        sb.AppendLine("          command: [\"aws\", \"s3\", \"cp\",");
        sb.AppendLine($"            \"{s3Path}\", \"/backup/dump.archive\", \"--endpoint-url\", \"{storageLink.Endpoint}\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: ACCESS_KEY");
        sb.AppendLine("            - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: SECRET_KEY");
        sb.AppendLine("            - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"              value: \"{storageLink.Region ?? "us-east-1"}\"");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        sb.AppendLine("        - name: wait-for-mongo");
        sb.AppendLine($"          image: {MongoImage(targetCluster.MongoVersion)}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"until mongosh \\\"{mongoshUri}\\\" --username admin --password \\\"${{MONGO_ADMIN_PASSWORD}}\\\" --authenticationDatabase admin --eval 'db.adminCommand({{ping:1}})' --quiet; do echo 'waiting for MongoDB...'; sleep 5; done\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {targetCluster.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: restore");
        sb.AppendLine($"          image: {MongoImage(targetCluster.MongoVersion)}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        // The admin database is left out: the dump holds every user with the password it had that day,
        // and --drop would replace the users on the server it lands on with those. The logins are
        // EntKube's (its records and the vault) or that server's own, never the backup's.
        sb.AppendLine($"          args: [\"mongorestore --uri=\\\"{mongoUri}\\\" --gzip --archive=/backup/dump.archive --drop --nsExclude='admin.*' --numInsertionWorkersPerCollection=1 --batchSize=100\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {targetCluster.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a restore Job that downloads a backup from S3 and runs mongorestore
    /// against an external MongoDB URI. The URI must include credentials if auth is
    /// required (e.g. mongodb://user:pass@host:27017/). No cluster-local admin
    /// secret is needed — the URI carries all authentication information.
    /// </summary>
    private static string BuildExternalRestoreManifest(
        string restoreName, MongoCluster sourceCluster, StorageLink storageLink,
        string sourceBackupName, string s3SecretName, string externalMongoUri)
    {
        string s3Path = $"s3://{storageLink.BucketName}/{sourceCluster.Name}/{sourceBackupName}.archive";

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {restoreName}");
        sb.AppendLine($"  namespace: {sourceCluster.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {sourceCluster.Name}");
        sb.AppendLine($"    entkube.io/restore-type: external");
        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 0");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: backup-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: download");
        sb.AppendLine("          image: amazon/aws-cli");
        sb.AppendLine("          command: [\"aws\", \"s3\", \"cp\",");
        sb.AppendLine($"            \"{s3Path}\", \"/backup/dump.archive\", \"--endpoint-url\", \"{storageLink.Endpoint}\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: ACCESS_KEY");
        sb.AppendLine("            - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {s3SecretName}");
        sb.AppendLine("                  key: SECRET_KEY");
        sb.AppendLine("            - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"              value: \"{storageLink.Region ?? "us-east-1"}\"");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: restore");
        sb.AppendLine($"          image: {MongoImage(sourceCluster.MongoVersion)}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        // The admin database is left out: the dump holds every user with the password it had that day,
        // and --drop would replace the users on the server it lands on with those. The logins are
        // EntKube's (its records and the vault) or that server's own, never the backup's.
        sb.AppendLine($"          args: [\"mongorestore --uri=\\\"{externalMongoUri}\\\" --gzip --archive=/backup/dump.archive --drop --nsExclude='admin.*' --numInsertionWorkersPerCollection=1 --batchSize=100\"]");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a CronJob manifest that runs mongodump on a schedule and uploads
    /// each archive to S3 at {bucket}/{name}/{job name}.archive, the name a restore looks for.
    /// The CronJob uses the mongo image matching the cluster version so upgrades
    /// keep the dump tool and server in sync.
    /// </summary>
    private static string BuildScheduledBackupCronJobManifest(
        MongoCluster mongo, StorageLink storageLink, string s3SecretName)
    {
        string host = $"{mongo.Name}-svc.{mongo.Namespace}.svc.cluster.local";
        string mongoUri = $"mongodb://admin:${{MONGO_ADMIN_PASSWORD}}@{host}:27017/?authSource=admin&replicaSet={mongo.Name}&readPreference=secondaryPreferred&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=5000&serverSelectionTimeoutMS=60000";
        string s3Base = $"s3://{storageLink.BucketName}/{mongo.Name}";

        StringBuilder sb = new();

        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: CronJob");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {mongo.Name}-scheduled-backup");
        sb.AppendLine($"  namespace: {mongo.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {mongo.Name}");
        sb.AppendLine("spec:");
        // CNPG uses a 6-field cron (seconds included); Kubernetes CronJob only accepts 5 fields.
        // Drop the leading seconds field when the schedule has 6 parts.
        string cronSchedule = mongo.BackupSchedule!;
        string[] parts = cronSchedule.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 6) cronSchedule = string.Join(' ', parts[1..]);

        sb.AppendLine($"  schedule: \"{cronSchedule}\"");
        sb.AppendLine("  concurrencyPolicy: Forbid");
        sb.AppendLine("  jobTemplate:");
        sb.AppendLine("    metadata:");
        sb.AppendLine("      labels:");
        sb.AppendLine($"        entkube.io/mongo-cluster: {mongo.Name}");
        sb.AppendLine("    spec:");
        sb.AppendLine("      backoffLimit: 0");
        // Backup history is reconstructed by scanning these Jobs, and that scan only runs when
        // someone opens the database page. At the previous 24 h TTL a nightly run that nobody
        // looked at within a day was garbage-collected before it was ever recorded — so a
        // schedule that was firing correctly still showed no backups. A week of retained Jobs
        // is a handful of tiny objects; CleanupOldBackupsAsync prunes beyond MaxBackups anyway.
        sb.AppendLine("      ttlSecondsAfterFinished: 604800");
        sb.AppendLine("      template:");
        sb.AppendLine("        spec:");
        sb.AppendLine("          restartPolicy: Never");
        sb.AppendLine("          volumes:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              emptyDir: {}");
        sb.AppendLine("          initContainers:");
        sb.AppendLine("            - name: dump");
        sb.AppendLine($"              image: {MongoImage(mongo.MongoVersion)}");
        sb.AppendLine("              command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"              args: [\"mongodump --uri=\\\"{mongoUri}\\\" --numParallelCollections=1 --gzip --archive=/backup/dump.archive\"]");
        sb.AppendLine("              env:");
        sb.AppendLine("                - name: MONGO_ADMIN_PASSWORD");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    secretKeyRef:");
        sb.AppendLine($"                      name: {mongo.Name}-admin-password");
        sb.AppendLine("                      key: password");
        sb.AppendLine("              volumeMounts:");
        sb.AppendLine("                - name: backup-data");
        sb.AppendLine("                  mountPath: /backup");
        sb.AppendLine("          containers:");
        sb.AppendLine("            - name: upload");
        sb.AppendLine("              image: amazon/aws-cli");
        sb.AppendLine("              command: [\"/bin/sh\", \"-c\"]");
        // The archive is named after the Job that makes it. EntKube records a scheduled backup
        // under its Job's name, and a restore and the expiry of old backups look for
        // {backup name}.archive; an archive named by the time of the upload was one they could
        // never find. The name comes from the job-name label Kubernetes puts on the Job's pod.
        // Without it the upload stops, because an empty name would overwrite one archive with
        // the next.
        sb.AppendLine($"              args: [\": \\\"${{JOB_NAME:?the pod has no job-name label, so the archive would have no name}}\\\" && aws s3 cp /backup/dump.archive \\\"{s3Base}/${{JOB_NAME}}.archive\\\" --endpoint-url {storageLink.Endpoint}\"]");
        sb.AppendLine("              env:");
        sb.AppendLine("                - name: JOB_NAME");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    fieldRef:");
        sb.AppendLine("                      fieldPath: metadata.labels['job-name']");
        sb.AppendLine("                - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    secretKeyRef:");
        sb.AppendLine($"                      name: {s3SecretName}");
        sb.AppendLine("                      key: ACCESS_KEY");
        sb.AppendLine("                - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    secretKeyRef:");
        sb.AppendLine($"                      name: {s3SecretName}");
        sb.AppendLine("                      key: SECRET_KEY");
        sb.AppendLine("                - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"                  value: \"{storageLink.Region ?? "us-east-1"}\"");
        sb.AppendLine("              volumeMounts:");
        sb.AppendLine("                - name: backup-data");
        sb.AppendLine("                  mountPath: /backup");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a migration Job that uses the same credential convention as managed clusters:
    /// source dump authenticates via {source.Name}-admin-password, beside the source; restore
    /// authenticates via the target's password in the Job's own Secret,
    /// {jobName}-target. The target host is reached via its service FQDN.
    /// </summary>
    private static string BuildMigrateFromExternalManifest(
        string jobName, MongoCluster source, MongoCluster target)
    {
        string sourceImage = MongoImage(source.MongoVersion);
        string targetImage = MongoImage(target.MongoVersion);

        string sourceHost = $"{source.Name}-svc.{source.Namespace}.svc.cluster.local";
        string sourceUri = $"mongodb://admin:${{SOURCE_ADMIN_PASSWORD}}@{sourceHost}:27017/?authSource=admin&replicaSet={source.Name}&readPreference=secondaryPreferred&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=5000&serverSelectionTimeoutMS=60000";

        string targetHost = $"{target.Name}-svc.{target.Namespace}.svc.cluster.local";
        string targetUri = $"mongodb://admin:${{TARGET_ADMIN_PASSWORD}}@{targetHost}:27017/?authSource=admin&replicaSet={target.Name}&socketTimeoutMS=0&connectTimeoutMS=30000&heartbeatFrequencyMS=5000&serverSelectionTimeoutMS=60000";

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: Job");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {jobName}");
        sb.AppendLine($"  namespace: {source.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/mongo-cluster: {source.Name}");
        sb.AppendLine($"    entkube.io/migration-target: {target.Name}");
        string sourceWaitUri2 = $"mongodb://admin:${{SOURCE_ADMIN_PASSWORD}}@{sourceHost}:27017/?authSource=admin&replicaSet={source.Name}&connectTimeoutMS=10000&serverSelectionTimeoutMS=15000";

        sb.AppendLine("spec:");
        sb.AppendLine("  backoffLimit: 2");
        sb.AppendLine("  ttlSecondsAfterFinished: 86400");
        sb.AppendLine("  template:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      restartPolicy: Never");
        sb.AppendLine("      volumes:");
        sb.AppendLine("        - name: backup-data");
        sb.AppendLine("          emptyDir: {}");
        sb.AppendLine("      initContainers:");
        sb.AppendLine("        - name: wait-for-source");
        sb.AppendLine($"          image: {sourceImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"until mongosh \\\"{sourceWaitUri2}\\\" --username admin --password \\\"${{SOURCE_ADMIN_PASSWORD}}\\\" --authenticationDatabase admin --eval 'db.adminCommand({{ping:1}})' --quiet; do echo 'waiting for source...'; sleep 10; done\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: SOURCE_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {source.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("        - name: dump-from-source");
        sb.AppendLine($"          image: {sourceImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"          args: [\"mongodump --uri=\\\"{sourceUri}\\\" --numParallelCollections=1 --gzip --archive=/backup/dump.archive\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: SOURCE_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {source.Name}-admin-password");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        sb.AppendLine("      containers:");
        sb.AppendLine("        - name: restore-to-managed");
        sb.AppendLine($"          image: {targetImage}");
        sb.AppendLine("          command: [\"/bin/sh\", \"-c\"]");
        // The admin database is left out: the dump holds every user with the password it had that day,
        // and --drop would replace the users on the server it lands on with those. The logins are
        // EntKube's (its records and the vault) or that server's own, never the backup's.
        sb.AppendLine($"          args: [\"mongorestore --uri=\\\"{targetUri}\\\" --gzip --archive=/backup/dump.archive --drop --nsExclude='admin.*' --numInsertionWorkersPerCollection=1 --batchSize=100\"]");
        sb.AppendLine("          env:");
        sb.AppendLine("            - name: TARGET_ADMIN_PASSWORD");
        sb.AppendLine("              valueFrom:");
        sb.AppendLine("                secretKeyRef:");
        sb.AppendLine($"                  name: {MigrationTargetSecretName(jobName)}");
        sb.AppendLine("                  key: password");
        sb.AppendLine("          volumeMounts:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              mountPath: /backup");
        return sb.ToString();
    }

    // ──────── JSON Parsing ────────

    /// <summary>
    /// Parses the MongoDBCommunity CRD JSON to extract phase and ready member count.
    /// Community Operator status fields: status.phase, status.currentMongoDBMembers.
    /// </summary>
    /// <summary>
    /// Persists version and databases discovered from the live MongoDBCommunity CRD into
    /// the EntKube database, so the cluster header shows them without a live K8s query.
    /// Only updates fields that are still at their "unknown" placeholder values, so manual
    /// edits are not overwritten on subsequent loads.
    /// </summary>
    private async Task PersistDiscoveredMetadataAsync(
        MongoCluster cluster, MongoClusterDetail detail, CancellationToken ct)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MongoCluster? record = await db.MongoClusters
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == cluster.Id, ct);

        if (record is null)
        {
            return;
        }

        bool changed = false;

        if (!string.IsNullOrEmpty(detail.Version)
            && (record.MongoVersion == "unknown" || record.MongoVersion != detail.Version))
        {
            record.MongoVersion = detail.Version;
            // Keep the in-memory cluster in sync so the UI reflects it immediately.
            cluster.MongoVersion = detail.Version;
            changed = true;
        }

        // Create MongoDatabase records for any databases discovered in spec.users that
        // are not already tracked. Existing databases are left untouched.
        HashSet<string> existingNames = record.Databases
            .Select(d => d.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach ((string dbName, string owner) in detail.DiscoveredDatabases)
        {
            if (existingNames.Contains(dbName))
            {
                continue;
            }

            MongoDatabase newDb = new()
            {
                Id = Guid.NewGuid(),
                MongoClusterId = record.Id,
                Name = dbName,
                Owner = string.IsNullOrEmpty(owner) ? dbName : owner,
                Status = MongoDatabaseStatus.Ready
            };

            db.Set<MongoDatabase>().Add(newDb);
            cluster.Databases.Add(newDb);
            existingNames.Add(dbName);
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    private static void ParseClusterStatus(string json, MongoClusterDetail detail)
    {
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = doc.RootElement;

        if (root.TryGetProperty("status", out System.Text.Json.JsonElement status))
        {
            if (status.TryGetProperty("phase", out System.Text.Json.JsonElement phase))
            {
                detail.Phase = phase.GetString() ?? "Unknown";
            }

            if (status.TryGetProperty("currentMongoDBMembers", out System.Text.Json.JsonElement members))
            {
                detail.ReadyMembers = members.GetInt32();
            }

            if (status.TryGetProperty("message", out System.Text.Json.JsonElement messageEl))
            {
                detail.Message = messageEl.GetString();
            }

            // Fall back to the most recent condition message if no top-level message.
            if (string.IsNullOrEmpty(detail.Message)
                && status.TryGetProperty("conditions", out System.Text.Json.JsonElement conditions)
                && conditions.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (System.Text.Json.JsonElement condition in conditions.EnumerateArray())
                {
                    if (condition.TryGetProperty("message", out System.Text.Json.JsonElement condMsg))
                    {
                        string? msg = condMsg.GetString();
                        if (!string.IsNullOrEmpty(msg))
                        {
                            detail.Message = msg;
                            break;
                        }
                    }
                }
            }
        }

        // Read spec.version (e.g. "6.0.5") and spec.users to discover databases.
        if (root.TryGetProperty("spec", out System.Text.Json.JsonElement spec))
        {
            if (spec.TryGetProperty("version", out System.Text.Json.JsonElement versionEl))
            {
                detail.Version = versionEl.GetString();
            }

            // spec.users[].roles[].db reveals which databases each user has access to.
            // Skip system databases that are always present.
            HashSet<string> systemDbs = ["admin", "local", "config"];

            if (spec.TryGetProperty("users", out System.Text.Json.JsonElement users)
                && users.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (System.Text.Json.JsonElement user in users.EnumerateArray())
                {
                    string? userName = user.TryGetProperty("name", out System.Text.Json.JsonElement nameEl2)
                        ? nameEl2.GetString() : null;

                    if (!user.TryGetProperty("roles", out System.Text.Json.JsonElement roles)
                        || roles.ValueKind != System.Text.Json.JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (System.Text.Json.JsonElement role in roles.EnumerateArray())
                    {
                        if (!role.TryGetProperty("db", out System.Text.Json.JsonElement dbEl))
                        {
                            continue;
                        }

                        string? dbName = dbEl.GetString();

                        if (string.IsNullOrEmpty(dbName) || systemDbs.Contains(dbName) || !seen.Add(dbName))
                        {
                            continue;
                        }

                        detail.DiscoveredDatabases.Add((dbName, userName ?? ""));
                    }
                }
            }
        }

        // Derive the endpoint from the resource metadata name, which is stored on the cluster record.
        if (root.TryGetProperty("metadata", out System.Text.Json.JsonElement metadata)
            && metadata.TryGetProperty("name", out System.Text.Json.JsonElement nameEl)
            && metadata.TryGetProperty("namespace", out System.Text.Json.JsonElement nsEl))
        {
            detail.Endpoint = $"{nameEl.GetString()}-svc.{nsEl.GetString()}.svc.cluster.local:27017";
        }
    }

    /// <summary>
    /// Parses a kubectl "get pods -o json" response into a list of MongoPodInfo.
    /// </summary>
    private static List<MongoPodInfo> ParsePodList(string json, string clusterName)
    {
        List<MongoPodInfo> pods = [];
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("items", out System.Text.Json.JsonElement items))
        {
            return pods;
        }

        string prefix = clusterName + "-";

        foreach (System.Text.Json.JsonElement item in items.EnumerateArray())
        {
            string podName = item.GetProperty("metadata").GetProperty("name").GetString() ?? "";

            // Only include StatefulSet member pods: {clusterName}-0, {clusterName}-1, ...
            // Skip Jobs, init containers, and any other pods in the namespace.
            if (!podName.StartsWith(prefix)) continue;
            string ordinal = podName[prefix.Length..];
            if (ordinal.Length == 0 || !ordinal.All(char.IsDigit)) continue;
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

            pods.Add(new MongoPodInfo
            {
                Name = podName,
                Status = podStatus,
                Ready = ready,
                Node = node,
                StartTime = startTime,
                Restarts = restarts
            });
        }

        return pods;
    }
}

/// <summary>
/// Detail view model for a managed MongoDB cluster.
/// </summary>
public class MongoClusterDetail
{
    public required MongoCluster Cluster { get; set; }
    public string Phase { get; set; } = "Unknown";
    public string? Message { get; set; }
    public int ReadyMembers { get; set; }
    public string? Endpoint { get; set; }
    public string? Version { get; set; }
    /// <summary>Databases discovered from spec.users roles in the MongoDBCommunity CRD.</summary>
    public List<(string DbName, string Owner)> DiscoveredDatabases { get; set; } = [];
    public List<MongoPodInfo> Pods { get; set; } = [];
    public List<MongoBackup> Backups { get; set; } = [];
    public string? SyncError { get; set; }

    /// <summary>The storage the cluster really has; null when it could not be read.</summary>
    public MongoStorageSnapshot? Storage { get; set; }
}

/// <summary>
/// Pod information for a MongoDB cluster member.
/// </summary>
public class MongoPodInfo
{
    public required string Name { get; set; }
    public string Status { get; set; } = "Unknown";
    public bool Ready { get; set; }
    public string? Node { get; set; }
    public DateTime? StartTime { get; set; }
    public int Restarts { get; set; }
}

/// <summary>
/// What the scheduled-backup CronJob looks like on the cluster right now — as opposed to the
/// schedule EntKube has stored, which only records the intent.
/// </summary>
public class MongoScheduledBackupStatus
{
    /// <summary>True when a CronJob for this cluster exists in the namespace.</summary>
    public bool Exists { get; init; }

    /// <summary>The schedule the CronJob actually carries (5-field cron, as Kubernetes requires).</summary>
    public string? AppliedSchedule { get; init; }

    public bool Suspended { get; init; }
    public DateTime? LastScheduleTime { get; init; }
    public DateTime? LastSuccessfulTime { get; init; }
    public int ActiveJobs { get; init; }

    /// <summary>Why backups are not running, in plain words. Null when everything checks out.</summary>
    public string? Problem { get; init; }

    public bool IsHealthy => Exists && !Suspended && Problem is null;
}
