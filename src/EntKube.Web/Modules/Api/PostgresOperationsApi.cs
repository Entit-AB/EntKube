using System.Text.RegularExpressions;
using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Data services' implementation of <see cref="IPostgresOperations"/>: the Databases tab's Postgres
/// clusters, for a caller that has no page.
///
/// <para>The story: an agent asks for something done to a Postgres cluster. First we make sure
/// everything it names is the tenant's — the cluster, the Kubernetes cluster under it, the storage
/// link, the database, the deployment — and that a database or binding named through a cluster or
/// deployment really belongs to it. Anything else is "not found", exactly as another tenant's would
/// be. Then we check the request the way the tab's form does, because <see cref="CnpgService"/>
/// trusts its form: names Kubernetes and Postgres will take, a version and an instance count the
/// form offers, a size Kubernetes can read. Then what would clash: a name taken, no operator to
/// run the cluster. Only then does the service act, and what it refuses comes back with its reason.</para>
///
/// <para>Nothing here hands out a password. Credentials go from the vault into Secrets; the answer
/// names the Secrets.</para>
/// </summary>
public sealed partial class PostgresOperationsApi(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    CnpgService cnpg,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.DataServices.IDataServicesApi dataServices,
    EntKube.Contracts.Delivery.IDeliveryApi delivery) : IPostgresOperations
{
    /// <summary>The versions the tab offers.</summary>
    private static readonly string[] PostgresVersions = ["18", "17", "16", "15", "14"];

    /// <summary>
    /// The longest name a new cluster may have. CNPG names its Services and companions after it
    /// (<c>-object-store</c> is the longest suffix EntKube adds) and a Service name stops at 63.
    /// </summary>
    private const int MaxNewClusterNameLength = 50;

    // ── Reading ──

    public async Task<IReadOnlyList<PostgresClusterView>> ListClustersAsync(
        Guid tenantId, Guid? environmentId, CancellationToken ct = default)
    {
        // The Kubernetes clusters are Fleet's: asked once, by the tenant, for their names and
        // environments — and the filter by environment is theirs too.
        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);

        List<CnpgCluster> stored = await cnpg.GetClustersAsync(tenantId, ct);

        return [.. stored
            .Where(c => environmentId is null
                || (kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k) && k.EnvironmentId == environmentId))
            .Select(c => View(c, kubernetes))];
    }

    public async Task<PostgresClusterDetail?> GetClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        CnpgCluster? stored = await cnpg.GetClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return null;
        }

        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);
        PostgresClusterView view = View(stored, kubernetes);
        string host = $"{stored.Name}-rw.{stored.Namespace}.svc.cluster.local";
        List<PostgresDatabaseView> databases = [.. stored.Databases.OrderBy(d => d.Name, StringComparer.Ordinal).Select(d => View(stored, d))];

        // The live half needs a way into the cluster. Without one we say so, rather than let the
        // service's "unable to reach" stand for every reason there is.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new PostgresClusterDetail(view, host, databases, null,
                "EntKube has no stored kubeconfig for the Kubernetes cluster this runs on, so its live state cannot be read.");
        }

        CnpgClusterDetail? live = await cnpg.GetClusterDetailAsync(tenantId, postgresClusterId, ct);

        if (live is null || live.Phase == "Unable to reach cluster")
        {
            return new PostgresClusterDetail(view, host, databases, null,
                "The Kubernetes cluster did not answer, so the live state could not be read.");
        }

        return new PostgresClusterDetail(view, host, databases, Live(live), null);
    }

    public async Task<IReadOnlyList<PostgresBindingView>?> ListBindingsAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        // The service lists every kind of database binding; these are the Postgres clusters' ones.
        List<DatabaseBinding> bindings = await cnpg.GetDatabaseBindingsAsync(tenantId, deploymentId, ct);

        return [.. bindings.Where(b => b.CnpgDatabase is not null).Select(View)];
    }

    // ── Creating and retiring clusters ──

    public async Task<PostgresChange<PostgresClusterView>> CreateClusterAsync(
        Guid tenantId, NewPostgresCluster request, CancellationToken ct = default)
    {
        // Where it is to run, and where its backups go, must be the tenant's.
        if (await fleet.GetClusterAsync(tenantId, request.KubernetesClusterId, ct) is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        if (request.StorageLinkId is { } linkId && await dataServices.GetStorageLinkAsync(tenantId, linkId, ct) is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // What the form would have offered, with the form's defaults where nothing was said.
        string name = (request.Name ?? "").Trim();
        string ns = (request.Namespace ?? "").Trim();
        int instances = request.Instances ?? 3;
        string version = request.PostgresVersion?.Trim() ?? "18";
        string size = request.StorageSize?.Trim() ?? "10Gi";
        int retentionDays = request.RetentionDays ?? 30;
        int maxBackups = request.MaxBackups ?? 20;
        string? schedule = string.IsNullOrWhiteSpace(request.BackupSchedule) ? null : request.BackupSchedule.Trim();

        string? wrong =
            WhyNotANewClusterName(name)
            ?? WhyNotANamespace(ns)
            ?? (instances is < 1 or > 3 ? "instances is 1, 2 or 3." : null)
            ?? (!PostgresVersions.Contains(version) ? $"postgresVersion is one of {string.Join(", ", PostgresVersions)}." : null)
            ?? (!CnpgStorage.IsValidSize(size) ? $"'{size}' is not a storage size. Use a Kubernetes quantity such as 10Gi." : null)
            ?? (retentionDays is < 1 or > 365 ? "retentionDays is 1 to 365." : null)
            ?? (maxBackups is < 1 or > 200 ? "maxBackups is 1 to 200." : null)
            ?? (schedule is not null && schedule.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 6
                ? "backupSchedule is a six-field cron, seconds first: '0 0 2 * * *' is 02:00 every day." : null);

        if (wrong is not null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(request.KubernetesClusterId, ns, name, ct) is { } taken)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused, taken, null);
        }

        // The operator runs the cluster; without it the manifest would sit there unread.
        bool operatorInstalled = (await catalog.GetComponentsForClusterAsync(tenantId, request.KubernetesClusterId, ct))
            .Any(c => c.Name == "cloudnative-pg" && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);

        if (!operatorInstalled)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                "The CloudNativePG operator is not installed on this Kubernetes cluster. Install the 'cloudnative-pg' component first.",
                null);
        }

        return await AttemptAsync(async () =>
        {
            CnpgCluster created = await cnpg.CreateClusterAsync(
                tenantId, request.KubernetesClusterId, name, ns, instances, size, request.StorageLinkId, schedule,
                retentionDays, maxBackups, version, ct);

            return await ViewOfAsync(tenantId, created.Id, ct);
        });
    }

    public async Task<PostgresChange<PostgresClusterView>> ImportClusterAsync(
        Guid tenantId, Guid kubernetesClusterId, string name, string @namespace, CancellationToken ct = default)
    {
        if (await fleet.GetClusterAsync(tenantId, kubernetesClusterId, ct) is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // An adopted cluster keeps the name it has, which Kubernetes already made a label of.
        string trimmedName = (name ?? "").Trim();
        string ns = (@namespace ?? "").Trim();

        if ((WhyNotALabel(trimmedName, "name") ?? WhyNotANamespace(ns)) is { } wrong)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(kubernetesClusterId, ns, trimmedName, ct) is { } taken)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused, taken, null);
        }

        return await AttemptAsync(async () =>
        {
            CnpgCluster imported = await cnpg.ImportClusterAsync(tenantId, kubernetesClusterId, trimmedName, ns, ct);

            return await ViewOfAsync(tenantId, imported.Id, ct);
        });
    }

    public async Task<PostgresChange> DeleteClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange.NotFound;
        }

        // ⚠️ The service deletes the resources, swallows any failure, and forgets the cluster all
        // the same. On the page someone sees what happened; here nobody is watching, and a cluster
        // EntKube has no way into would be forgotten while it went on running with its data.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new PostgresChange(PostgresOutcome.Refused,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so it cannot delete "
                + "it there — only forget it while it kept running. Nothing was changed."
                + (stored.IsExternal ? " To forget an adopted cluster on purpose, use UnregisterPostgresCluster." : ""));
        }

        return await AttemptAsync(() => cnpg.DeleteClusterAsync(tenantId, postgresClusterId, ct));
    }

    public async Task<PostgresChange> UnregisterClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange.NotFound;
        }

        // Forgetting is for what EntKube only adopted, as on the page. A cluster it created is
        // deleted, or it would run on with nobody in EntKube knowing it was there.
        if (!stored.IsExternal)
        {
            return new PostgresChange(PostgresOutcome.Refused,
                $"{stored.Name} was created by EntKube, so it is deleted rather than unregistered: DeletePostgresCluster.");
        }

        // EntKube's own records only; nothing on the cluster is touched, so nothing there can refuse.
        await cnpg.UnregisterClusterAsync(tenantId, postgresClusterId, ct);

        return PostgresChange.Done;
    }

    // ── Everyday work on a cluster ──

    public async Task<PostgresChange<PostgresStorageView>> ExpandStorageAsync(
        Guid tenantId, Guid postgresClusterId, string size, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, postgresClusterId, ct) is null)
        {
            return PostgresChange<PostgresStorageView>.NotFound;
        }

        string requested = (size ?? "").Trim();

        if (!CnpgStorage.IsValidSize(requested))
        {
            return new PostgresChange<PostgresStorageView>(PostgresOutcome.Invalid,
                $"'{requested}' is not a storage size. Use a Kubernetes quantity such as 400Gi or 1Ti.", null);
        }

        // The service refuses a shrink, a size it cannot read, and a class that will not grow.
        return await AttemptAsync(async () => Storage(await cnpg.ExpandStorageAsync(tenantId, postgresClusterId, requested, ct)));
    }

    public async Task<PostgresChange> RestartClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, postgresClusterId, ct) is null)
        {
            return PostgresChange.NotFound;
        }

        return await AttemptAsync(() => cnpg.RestartClusterAsync(tenantId, postgresClusterId, ct));
    }

    public async Task<PostgresChange<string>> ReapplyClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, postgresClusterId, ct) is null)
        {
            return PostgresChange<string>.NotFound;
        }

        // The service answers with what Kubernetes said, or why it could not apply.
        KubernetesOperationResult<string> applied = await cnpg.ReapplyClusterManifestsAsync(tenantId, postgresClusterId, ct);

        return applied.IsSuccess
            ? new PostgresChange<string>(PostgresOutcome.Done, null, applied.Data ?? "")
            : new PostgresChange<string>(PostgresOutcome.Failed, applied.Error, null);
    }

    // ── Databases ──

    public async Task<PostgresChange<PostgresDatabaseView>> CreateDatabaseAsync(
        Guid tenantId, Guid postgresClusterId, string name, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresDatabaseView>.NotFound;
        }

        string trimmed = (name ?? "").Trim();

        if (PostgresNames.WhyNotANewDatabaseName(trimmed) is { } wrong)
        {
            return new PostgresChange<PostgresDatabaseView>(PostgresOutcome.Invalid, wrong, null);
        }

        if (stored.Databases.Any(d => d.Name == trimmed))
        {
            return new PostgresChange<PostgresDatabaseView>(PostgresOutcome.Refused,
                $"{stored.Name} already has a database named '{trimmed}'.", null);
        }

        return await AttemptAsync(async () => View(stored, await cnpg.CreateDatabaseAsync(tenantId, postgresClusterId, trimmed, ct)));
    }

    public async Task<PostgresChange<PostgresDatabaseView>> ImportDatabaseAsync(
        Guid tenantId, Guid postgresClusterId, string name, string owner, string password, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresDatabaseView>.NotFound;
        }

        // An imported database keeps the names it has on the server, however unusual — as long as
        // they can stay inside their quotes in the SQL EntKube will later write about them.
        string? wrong =
            (PostgresNames.WhyNotSafeInSql(name) is { } badName ? $"name: {badName}" : null)
            ?? (PostgresNames.WhyNotSafeInSql(owner) is { } badOwner ? $"owner: {badOwner}" : null)
            ?? (string.IsNullOrEmpty(password) ? "password is the owner's password, which EntKube keeps in the vault and delivers." : null);

        if (wrong is not null)
        {
            return new PostgresChange<PostgresDatabaseView>(PostgresOutcome.Invalid, wrong, null);
        }

        if (stored.Databases.Any(d => d.Name == name))
        {
            return new PostgresChange<PostgresDatabaseView>(PostgresOutcome.Refused,
                $"{stored.Name} already has a database named '{name}'.", null);
        }

        // Nothing runs on the server: the record and the vault, both checked for above, so there is
        // no refusal left for the service to give.
        CnpgDatabase imported = await cnpg.ImportDatabaseAsync(tenantId, postgresClusterId, name, owner, password, ct);

        return new PostgresChange<PostgresDatabaseView>(PostgresOutcome.Done, null, View(stored, imported));
    }

    public async Task<PostgresChange> DeleteDatabaseAsync(
        Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct = default)
    {
        if (!await DatabaseIsInClusterAsync(tenantId, postgresClusterId, databaseId, ct))
        {
            return PostgresChange.NotFound;
        }

        return await AttemptAsync(() => cnpg.DeleteDatabaseAsync(tenantId, postgresClusterId, databaseId, ct));
    }

    public async Task<PostgresChange> RotatePasswordAsync(
        Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct = default)
    {
        if (!await DatabaseIsInClusterAsync(tenantId, postgresClusterId, databaseId, ct))
        {
            return PostgresChange.NotFound;
        }

        return await AttemptAsync(() => cnpg.RotateDatabasePasswordAsync(tenantId, postgresClusterId, databaseId, ct));
    }

    public async Task<PostgresChange> SyncCredentialsAsync(
        Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct = default)
    {
        if (!await DatabaseIsInClusterAsync(tenantId, postgresClusterId, databaseId, ct))
        {
            return PostgresChange.NotFound;
        }

        return await AttemptAsync(() => cnpg.SyncDatabaseCredentialsToK8sAsync(tenantId, postgresClusterId, databaseId, ct));
    }

    // ── Bindings ──

    public async Task<PostgresChange<PostgresBindingAdded>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, Guid databaseId, string secretName, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return PostgresChange<PostgresBindingAdded>.NotFound;
        }

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        CnpgDatabase? database = await db.CnpgDatabases.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.CnpgCluster.TenantId == tenantId, ct);

        if (database is null)
        {
            return PostgresChange<PostgresBindingAdded>.NotFound;
        }

        string secret = (secretName ?? "").Trim();

        if (!SecretName().IsMatch(secret) || secret.Length > 253)
        {
            return new PostgresChange<PostgresBindingAdded>(PostgresOutcome.Invalid,
                "secretName is a Kubernetes Secret name: lower-case letters, digits, '-' and '.', "
                + "starting and ending with a letter or digit.", null);
        }

        // Once per database, and one database per Secret: two databases written into one Secret
        // would overwrite each other's HOST, USERNAME and PASSWORD.
        List<DatabaseBinding> existing = await db.DatabaseBindings.AsNoTracking()
            .Where(b => b.AppDeploymentId == deploymentId)
            .ToListAsync(ct);

        if (existing.Any(b => b.CnpgDatabaseId == databaseId))
        {
            return new PostgresChange<PostgresBindingAdded>(PostgresOutcome.Refused,
                "This deployment is already bound to that database.", null);
        }

        if (existing.Any(b => b.KubernetesSecretName == secret))
        {
            return new PostgresChange<PostgresBindingAdded>(PostgresOutcome.Refused,
                $"The deployment's Secret '{secret}' already carries another database's credentials.", null);
        }

        DatabaseBinding added = await cnpg.AddCnpgDatabaseBindingAsync(tenantId, deploymentId, databaseId, secret, ct);

        // The binding stands; delivering into the namespace is tried at once, as the page does, and
        // what stopped it is said rather than undoing the binding.
        string? deliveryError = null;

        try
        {
            await cnpg.SyncDatabaseCredentialsToK8sAsync(tenantId, database.CnpgClusterId, databaseId, ct);
        }
        catch (Exception failed) when (failed is not OperationCanceledException)
        {
            deliveryError = failed.Message;
        }

        DatabaseBinding stored = (await cnpg.GetDatabaseBindingsAsync(tenantId, deploymentId, ct)).Single(b => b.Id == added.Id);

        return new PostgresChange<PostgresBindingAdded>(PostgresOutcome.Done, null,
            new PostgresBindingAdded(View(stored), deliveryError is null, deliveryError));
    }

    public async Task<PostgresChange> RemoveBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return PostgresChange.NotFound;
        }

        // The deployment's own Postgres binding, not one named through it.
        await using (DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            bool ours = await db.DatabaseBindings.AnyAsync(
                b => b.Id == bindingId && b.AppDeploymentId == deploymentId && b.CnpgDatabaseId != null, ct);

            if (!ours)
            {
                return PostgresChange.NotFound;
            }
        }

        await cnpg.RemoveDatabaseBindingAsync(tenantId, bindingId, ct);

        return PostgresChange.Done;
    }

    // ── Backups, restore and upgrades ──

    public async Task<PostgresChange<IReadOnlyList<PostgresBackupView>>> ListBackupsAsync(
        Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, postgresClusterId, ct) is null)
        {
            return PostgresChange<IReadOnlyList<PostgresBackupView>>.NotFound;
        }

        // Only the cluster knows its backups. When it cannot be asked, the answer says so, and is
        // never an empty list that would read as "there are none".
        return await AttemptAsync(async () =>
        {
            List<CnpgBackup> backups = await cnpg.ListBackupsAsync(tenantId, postgresClusterId, ct);
            IReadOnlyList<PostgresBackupView> views = [.. backups.Select(Backup)];
            return views;
        });
    }

    public async Task<PostgresChange<PostgresBackupView>> BackUpAsync(
        Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresBackupView>.NotFound;
        }

        // A backup goes to the cluster's backup storage; the page offers no button without one.
        if (stored.StorageLinkId is null)
        {
            return new PostgresChange<PostgresBackupView>(PostgresOutcome.Refused,
                $"{stored.Name} has no backup storage, so there is nowhere to put a backup.", null);
        }

        return await AttemptAsync(async () => Backup(await cnpg.BackupAsync(tenantId, postgresClusterId, ct)));
    }

    public async Task<PostgresChange<PostgresClusterView>> SetBackupSettingsAsync(
        Guid tenantId, Guid postgresClusterId, string? schedule, int? retentionDays, int? maxBackups, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // What was not sent stays as it is. An empty schedule is a request to stop scheduled
        // backups, which the service takes as an empty string.
        string? newSchedule = schedule is null ? null : schedule.Trim();
        int retention = retentionDays ?? stored.RetentionDays;
        int limit = maxBackups ?? stored.MaxBackups;

        string? wrong =
            (newSchedule is { Length: > 0 } && newSchedule.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 6
                ? "schedule is a six-field cron, seconds first: '0 0 2 * * *' is 02:00 every day. An empty schedule stops scheduled backups." : null)
            ?? (retention is < 1 or > 365 ? "retentionDays is 1 to 365." : null)
            ?? (limit is < 1 or > 200 ? "maxBackups is 1 to 200." : null);

        if (wrong is not null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid, wrong, null);
        }

        // ⚠️ The service saves first and applies after. On the page a failure in between shows and
        // the next save tries again; here it would leave settings recorded that the cluster never
        // got. So a cluster with backup storage, which the settings are applied to, must be one
        // EntKube can reach before anything is saved.
        if (stored.StorageLinkId is not null && await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Failed,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so the settings "
                + "could not be applied there. Nothing was saved.", null);
        }

        return await AttemptAsync(async () =>
        {
            await cnpg.UpdateBackupSettingsAsync(tenantId, postgresClusterId, newSchedule, retention, limit, ct);
            return await ViewOfAsync(tenantId, postgresClusterId, ct);
        });
    }

    public async Task<PostgresChange<PostgresBackupCleanup>> CleanUpBackupsAsync(
        Guid tenantId, Guid postgresClusterId, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresBackupCleanup>.NotFound;
        }

        // An adopted cluster's backups were made by whoever runs it. EntKube's limit is not theirs.
        if (stored.IsExternal)
        {
            return new PostgresChange<PostgresBackupCleanup>(PostgresOutcome.Refused,
                $"{stored.Name} was adopted, not created by EntKube: its backups were made by whoever runs it, "
                + "and are not EntKube's to delete.", null);
        }

        // The service keeps the newest completed backups up to the limit, and says so when it
        // could not list them rather than answering "none removed".
        int limit = stored.MaxBackups > 0 ? stored.MaxBackups : 20;

        return await AttemptAsync(async () =>
            new PostgresBackupCleanup(await cnpg.CleanupOldBackupsAsync(tenantId, postgresClusterId, ct), limit));
    }

    public async Task<PostgresChange<PostgresClusterView>> RestoreAsync(
        Guid tenantId, Guid postgresClusterId, PostgresRestore restore, CancellationToken ct = default)
    {
        CnpgCluster? source = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (source is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // The new cluster is named like any new one. The moment and the backup are written into its
        // manifest, so they are held to what a restore can mean: a moment already past, and a
        // backup named the way Barman names them.
        string name = (restore.Name ?? "").Trim();
        string? backupId = string.IsNullOrWhiteSpace(restore.BackupId) ? null : restore.BackupId.Trim();

        string? wrong =
            WhyNotANewClusterName(name)
            ?? (restore.TargetTime is { } at && at > DateTimeOffset.UtcNow
                ? "targetTime is in the future; a restore recovers to a moment that has passed." : null)
            ?? (restore.TargetTime is not null && backupId is not null
                ? "Name a targetTime or a backupId, not both: a backup is restored as it was taken." : null)
            ?? (backupId is not null && !BarmanBackupId().IsMatch(backupId)
                ? "backupId is a backup's `backupId` from ListPostgresBackups, such as 20261201T020000." : null);

        if (wrong is not null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid, wrong, null);
        }

        if (source.StorageLinkId is null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{source.Name} has no backup storage, so it has no backups to restore from.", null);
        }

        // The restored cluster runs beside the source, in its namespace.
        if (await NameTakenAsync(source.KubernetesClusterId, source.Namespace, name, ct) is { } taken)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused, taken, null);
        }

        // A named backup must be one that finished: a restore from anything else never comes up,
        // and nobody would be watching it not come up.
        if (backupId is not null)
        {
            List<CnpgBackup> backups;

            try
            {
                backups = await cnpg.ListBackupsAsync(tenantId, postgresClusterId, ct);
            }
            catch (InvalidOperationException unlisted)
            {
                return new PostgresChange<PostgresClusterView>(PostgresOutcome.Failed, unlisted.Message, null);
            }

            if (!backups.Any(b => b.BarmanId == backupId && b.Status == CnpgBackupStatus.Completed))
            {
                return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                    $"{source.Name} has no completed backup with backupId {backupId}. ListPostgresBackups shows them.", null);
            }
        }

        return await AttemptAsync(async () =>
        {
            CnpgCluster restored = await cnpg.RestoreAsync(
                tenantId, postgresClusterId, name, restore.TargetTime?.UtcDateTime, backupId, ct);

            return await ViewOfAsync(tenantId, restored.Id, ct);
        });
    }

    public async Task<PostgresChange<PostgresClusterView>> UpgradeAsync(
        Guid tenantId, Guid postgresClusterId, string version, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // The version becomes the image tag the cluster runs, so it is one EntKube runs and nothing more.
        string target = (version ?? "").Trim();

        if (!PostgresImageVersion().IsMatch(target))
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid,
                "version is a PostgreSQL version EntKube runs: 14 to 18, optionally with a minor version such as 18.1.", null);
        }

        // An upgrade writes EntKube's own manifest over the cluster, which for an adopted cluster
        // would replace however its owners set it up.
        if (stored.IsExternal)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} was adopted, not created by EntKube: its spec is not EntKube's to rewrite.", null);
        }

        // A version whose major part cannot be read counts as crossing one, as on the page.
        if (MajorOf(stored.PostgresVersion) is not { } current || current != MajorOf(target))
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} runs PostgreSQL {stored.PostgresVersion}, and {target} is another major version. "
                + "MajorUpgradePostgresCluster does that, with the cluster offline while pg_upgrade runs.", null);
        }

        return await AttemptAsync(async () =>
        {
            await cnpg.UpgradeClusterAsync(tenantId, postgresClusterId, target, ct);
            return await ViewOfAsync(tenantId, postgresClusterId, ct);
        });
    }

    public async Task<PostgresChange<PostgresClusterView>> MajorUpgradeAsync(
        Guid tenantId, Guid postgresClusterId, string version, bool withoutRecentBackup, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // The version becomes the image the cluster runs, so it is one EntKube runs and nothing more.
        string target = (version ?? "").Trim();

        if (!PostgresImageVersion().IsMatch(target))
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid,
                "version is a PostgreSQL version EntKube runs: 14 to 18, optionally with a minor version such as 18.1.", null);
        }

        // The upgrade writes EntKube's own manifest over the cluster, which for an adopted cluster
        // would replace however its owners set it up.
        if (stored.IsExternal)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} was adopted, not created by EntKube: its spec is not EntKube's to rewrite.", null);
        }

        // pg_upgrade goes forward only. Within one major the rolling upgrade does the work, with the
        // cluster up throughout; a version whose major cannot be read is not one to upgrade from.
        if (MajorOf(stored.PostgresVersion) is not { } current || MajorOf(target) is not { } next || next <= current)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} runs PostgreSQL {stored.PostgresVersion}, and a major upgrade goes to a later major "
                + $"version than that. Within one major version, UpgradePostgresCluster rolls the cluster to {target} "
                + "with it up throughout.", null);
        }

        // The way back is a completed backup from the last 24 hours. A cluster without a bucket has
        // none, which is known without asking the cluster; whether one with a bucket has a recent
        // backup is the cluster's to say, and the service asks it before anything is written.
        if (!withoutRecentBackup && stored.StorageLinkId is null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} has no backup storage, so there is no backup to go back to if the upgrade fails. "
                + "Assign an S3 bucket and take a backup first, or send withoutRecentBackup: true if the data can be lost.", null);
        }

        // From here the service upgrades the cluster, and once it starts writing it finishes, whether
        // or not this request is still waiting.
        return await AttemptAsync(async () =>
        {
            await cnpg.MajorUpgradeAsync(tenantId, postgresClusterId, target, withoutRecentBackup, ct);
            return await ViewOfAsync(tenantId, postgresClusterId, ct);
        });
    }

    public async Task<PostgresChange<PostgresClusterView>> RestoreInPlaceAsync(
        Guid tenantId, Guid postgresClusterId, PostgresRestoreInPlace restore, CancellationToken ct = default)
    {
        CnpgCluster? stored = await FindClusterAsync(tenantId, postgresClusterId, ct);

        if (stored is null)
        {
            return PostgresChange<PostgresClusterView>.NotFound;
        }

        // One moment to return to: a time that has passed, or the moment a named backup finished.
        // The backup is named the way Barman names them, as it is looked up among the cluster's.
        string? backupId = string.IsNullOrWhiteSpace(restore.BackupId) ? null : restore.BackupId.Trim();

        string? wrong =
            (restore.TargetTime is null && backupId is null
                ? "Name the moment to return to: a targetTime, or the backupId of a completed backup to return to the moment it finished." : null)
            ?? (restore.TargetTime is not null && backupId is not null
                ? "Name a targetTime or a backupId, not both." : null)
            ?? (restore.TargetTime is { } at && at > DateTimeOffset.UtcNow
                ? "targetTime is in the future; a restore returns the cluster to a moment that has passed." : null)
            ?? (backupId is not null && !BarmanBackupId().IsMatch(backupId)
                ? "backupId is a backup's `backupId` from ListPostgresBackups, such as 20261201T020000." : null);

        if (wrong is not null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Invalid, wrong, null);
        }

        // The restore deletes the cluster first. An adopted one is not EntKube's to delete, and one
        // without a bucket has nothing to recover from.
        if (stored.IsExternal)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} was adopted, not created by EntKube: it is not EntKube's to delete and recreate.", null);
        }

        if (stored.StorageLinkId is null)
        {
            return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                $"{stored.Name} has no backup storage, so it has no backups to restore from.", null);
        }

        // A named backup is a moment: the one it finished at, as the page restores it. It must be one
        // that completed, or there is nothing to return to.
        DateTime moment;

        if (backupId is not null)
        {
            List<CnpgBackup> backups;

            try
            {
                backups = await cnpg.ListBackupsAsync(tenantId, postgresClusterId, ct);
            }
            catch (InvalidOperationException unlisted)
            {
                return new PostgresChange<PostgresClusterView>(PostgresOutcome.Failed, unlisted.Message, null);
            }

            if (backups.FirstOrDefault(b => b.BarmanId == backupId && b.Status == CnpgBackupStatus.Completed)
                is not { CompletedAt: DateTime finished })
            {
                return new PostgresChange<PostgresClusterView>(PostgresOutcome.Refused,
                    $"{stored.Name} has no completed backup with backupId {backupId}. ListPostgresBackups shows them.", null);
            }

            moment = finished;
        }
        else
        {
            moment = restore.TargetTime!.Value.UtcDateTime;
        }

        // The service checks again that a backup finished before the moment, asking the cluster,
        // before it deletes anything; once it has deleted, it finishes, whether or not this request
        // is still waiting. A failure after the delete says the backups are untouched.
        return await AttemptAsync(async () =>
        {
            await cnpg.RestoreInPlaceAsync(tenantId, postgresClusterId, moment, ct);
            return await ViewOfAsync(tenantId, postgresClusterId, ct);
        });
    }

    /// <summary>"18" of "18", "18.1" or "18-bookworm"; null when there is no number to read.</summary>
    private static int? MajorOf(string version)
        => int.TryParse(version.Split('.')[0].Split('-')[0], out int major) ? major : null;

    // ── What every request asks first ──

    private async Task<CnpgCluster?> FindClusterAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.CnpgClusters.AsNoTracking()
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == postgresClusterId && c.TenantId == tenantId, ct);
    }

    private async Task<bool> DatabaseIsInClusterAsync(Guid tenantId, Guid postgresClusterId, Guid databaseId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.CnpgDatabases.AnyAsync(d => d.Id == databaseId && d.CnpgClusterId == postgresClusterId
            && d.CnpgCluster.TenantId == tenantId, ct);
    }

    /// <summary>A Postgres cluster already of that name in that namespace, said as a refusal; null when free.</summary>
    private async Task<string?> NameTakenAsync(Guid kubernetesClusterId, string ns, string name, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        bool taken = await db.CnpgClusters.AnyAsync(
            c => c.KubernetesClusterId == kubernetesClusterId && c.Namespace == ns && c.Name == name, ct);

        return taken ? $"There is already a Postgres cluster named '{name}' in namespace '{ns}' on that Kubernetes cluster." : null;
    }

    private async Task<Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary>> KubernetesClustersAsync(Guid tenantId, CancellationToken ct)
        => (await fleet.GetClustersAsync(tenantId, ct)).ToDictionary(c => c.Id);

    private async Task<PostgresClusterView> ViewOfAsync(Guid tenantId, Guid postgresClusterId, CancellationToken ct)
    {
        CnpgCluster stored = await cnpg.GetClusterAsync(tenantId, postgresClusterId, ct)
            ?? throw new InvalidOperationException("The cluster was recorded and then could not be read back.");

        return View(stored, await KubernetesClustersAsync(tenantId, ct));
    }

    /// <summary>
    /// The service's answer, or its refusal. It says no by throwing <see cref="InvalidOperationException"/>
    /// with the reason — no kubeconfig, a cluster that will not answer, storage that cannot grow — and
    /// by then every check of ours has passed, so the reason is the caller's to read.
    /// </summary>
    private static async Task<PostgresChange<T>> AttemptAsync<T>(Func<Task<T>> act) where T : class
    {
        try
        {
            return new PostgresChange<T>(PostgresOutcome.Done, null, await act());
        }
        catch (InvalidOperationException refused)
        {
            return new PostgresChange<T>(PostgresOutcome.Failed, refused.Message, null);
        }
    }

    private static async Task<PostgresChange> AttemptAsync(Func<Task> act)
    {
        try
        {
            await act();
            return PostgresChange.Done;
        }
        catch (InvalidOperationException refused)
        {
            return new PostgresChange(PostgresOutcome.Failed, refused.Message);
        }
    }

    // ── Names ──

    private static string? WhyNotANewClusterName(string name)
        => name.Length > MaxNewClusterNameLength
            ? $"name is at most {MaxNewClusterNameLength} characters, so the Services CloudNativePG names after it still fit."
            : WhyNotALabel(name, "name");

    /// <summary>
    /// A cluster name becomes a Service name, which Kubernetes holds to a DNS label that starts with
    /// a letter.
    /// </summary>
    private static string? WhyNotALabel(string value, string field)
        => value.Length is > 0 and <= 63 && ServiceLabel().IsMatch(value)
            ? null
            : $"{field} is lower-case letters, digits and '-', starting with a letter and ending with a letter or digit, at most 63 characters.";

    private static string? WhyNotANamespace(string ns)
        => ns.Length is > 0 and <= 63 && NamespaceLabel().IsMatch(ns)
            ? null
            : "namespace is lower-case letters, digits and '-', starting and ending with a letter or digit, at most 63 characters.";

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex ServiceLabel();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NamespaceLabel();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex SecretName();

    /// <summary>Barman's name for a backup: the moment it started, as <c>20261201T020000</c>.</summary>
    [GeneratedRegex(@"^[0-9]{8}T[0-9]{6}$")]
    private static partial Regex BarmanBackupId();

    /// <summary>A major version EntKube runs, with an optional minor: an image tag of the PostgreSQL images.</summary>
    [GeneratedRegex(@"^1[4-8](\.[0-9]{1,2})?$")]
    private static partial Regex PostgresImageVersion();

    // ── Views: the entities never leave this class ──

    private static PostgresClusterView View(CnpgCluster c, Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes)
    {
        kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k);

        return new PostgresClusterView(
            c.Id, c.Name, c.Namespace,
            c.KubernetesClusterId, k?.Name ?? "", k?.EnvironmentId ?? Guid.Empty, k?.EnvironmentName ?? "",
            c.PostgresVersion, c.Instances, c.StorageSize,
            c.StorageLinkId, c.StorageLinkId is not null, c.BackupSchedule, c.RetentionDays, c.MaxBackups,
            c.IsExternal, c.Status.ToString(), c.LastError, c.Databases.Count, c.CreatedAt);
    }

    private static PostgresDatabaseView View(CnpgCluster cluster, CnpgDatabase d)
        => new(d.Id, d.Name, d.Owner, d.Status.ToString(), $"{cluster.Name}-{d.Name}-credentials", d.CreatedAt);

    private static PostgresBackupView Backup(CnpgBackup b)
        => new(b.Name, b.Type.ToString(), b.Status.ToString(), b.StartedAt, b.CompletedAt, b.BarmanId);

    private static PostgresBindingView View(DatabaseBinding b)
        => new(b.Id, b.CnpgDatabaseId!.Value, b.CnpgDatabase!.Name, b.CnpgDatabase.CnpgClusterId,
            b.CnpgDatabase.CnpgCluster.Name, b.KubernetesSecretName, b.SyncEnabled, b.LastSyncedAt, b.CreatedAt);

    private static PostgresLiveState Live(CnpgClusterDetail d)
        => new(d.Phase, d.ReadyInstances, d.CurrentPrimary, d.CurrentTimeline, d.ReplicationLagBytes,
            [.. d.Pods.Select(p => new PostgresPodView(p.Name, p.Role, p.Status, p.Ready, p.Node, p.StartTime, p.ReplicationLagBytes, p.Restarts))],
            d.ConfigurationDrift.ToString(), d.ConfigurationDriftText,
            d.Storage is null ? null : Storage(d.Storage));

    private static PostgresStorageView Storage(CnpgStorageSnapshot s)
        => new(s.SpecSize, s.WalSpecSize, s.StorageClass, s.ResizeInUseVolumes, s.AllowVolumeExpansion, s.EffectiveSize,
            [.. s.Volumes.Select(v => new PostgresVolumeView(v.PvcName, v.Role, v.Instance, v.Requested, v.Capacity, v.StorageClass, v.Resizing))]);
}
