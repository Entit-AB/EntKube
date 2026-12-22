using System.Text.RegularExpressions;
using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Data services' implementation of <see cref="IMongoOperations"/>: the Databases tab's MongoDB
/// clusters, for a caller that has no page.
///
/// <para>The story: an agent asks for something done to a MongoDB cluster. First we make sure
/// everything it names belongs to the tenant: the cluster, the Kubernetes cluster under it, the
/// storage link, the database, the deployment. A database or binding named through a cluster or
/// deployment must also really belong to that cluster or deployment. Anything else is "not found",
/// exactly as another tenant's would be.</para>
///
/// <para>Then we check the request the way the tab's form does, because <see cref="MongoService"/>
/// trusts its form: names Kubernetes and MongoDB will take, a member count and a version the form
/// offers, sizes Kubernetes can read. Then what would clash: a name taken, no operator to run the
/// cluster, a cluster EntKube only adopted. Only then does the service act, and if it refuses, the
/// refusal comes back with its reason.</para>
///
/// <para>An adopted cluster (<c>IsExternal</c>) was not made by EntKube, and EntKube has no admin
/// password for it in the vault. So its databases are registered and unregistered, not created and
/// deleted, the cluster is unregistered rather than deleted, and its spec is not EntKube's to
/// resize.</para>
///
/// <para>Nothing here hands out a password or a connection string. Credentials go from the vault
/// into Secrets; the answer names the Secrets. An adopted cluster's external URI is never read
/// back, because it can carry a password.</para>
/// </summary>
public sealed partial class MongoOperationsApi(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    MongoService mongo,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.DataServices.IDataServicesApi dataServices,
    EntKube.Contracts.Delivery.IDeliveryApi delivery) : IMongoOperations
{
    /// <summary>
    /// The longest name a new cluster may have. EntKube names the cluster's Jobs after it, and the
    /// longest of those, <c>{name}-atlas-restore-{yyyyMMdd-HHmmss}</c>, must still fit in 63.
    /// </summary>
    private const int MaxNewClusterNameLength = 33;

    // ── Reading ──

    public async Task<IReadOnlyList<MongoClusterView>> ListClustersAsync(
        Guid tenantId, Guid? environmentId, CancellationToken ct = default)
    {
        // The Kubernetes clusters belong to Fleet. We ask Fleet once, for the tenant, for their
        // names and environments, and filter by environment using Fleet's answer.
        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);

        List<MongoCluster> stored = await mongo.GetClustersAsync(tenantId, ct);

        return [.. stored
            .Where(c => environmentId is null
                || (kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k) && k.EnvironmentId == environmentId))
            .Select(c => View(c, kubernetes))];
    }

    public async Task<MongoClusterDetailView?> GetClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return null;
        }

        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);
        string host = $"{stored.Name}-svc.{stored.Namespace}.svc.cluster.local";

        // The live half needs a way into the cluster. Without one we say so, rather than let the
        // service's "unable to reach" stand for every reason there is.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new MongoClusterDetailView(View(stored, kubernetes), host, Databases(stored), null,
                "EntKube has no stored kubeconfig for the Kubernetes cluster this runs on, so its live state cannot be read.");
        }

        // The page's detail: the replica set's status and pods, and the databases it really has,
        // which the service records as it finds them. So the databases are read back after it.
        EntKube.Web.Services.MongoClusterDetail? live = await mongo.GetClusterDetailAsync(tenantId, mongoClusterId, ct);
        MongoCluster current = await FindClusterAsync(tenantId, mongoClusterId, ct) ?? stored;

        if (live is null || live.Phase == "Unable to reach cluster")
        {
            return new MongoClusterDetailView(View(current, kubernetes), host, Databases(current), null,
                "The Kubernetes cluster did not answer, so the live state could not be read.");
        }

        return new MongoClusterDetailView(View(current, kubernetes), host, Databases(current), Live(live), null);
    }

    public async Task<IReadOnlyList<MongoBindingView>?> ListBindingsAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<DatabaseBinding> bindings = await db.DatabaseBindings.AsNoTracking()
            .Include(b => b.MongoDatabase!).ThenInclude(d => d.MongoCluster)
            .Where(b => b.AppDeploymentId == deploymentId && b.MongoDatabaseId != null
                && b.MongoDatabase!.MongoCluster.TenantId == tenantId)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);

        return [.. bindings.Select(View)];
    }

    // ── Creating and retiring clusters ──

    public async Task<MongoChange<MongoClusterView>> CreateClusterAsync(
        Guid tenantId, NewMongoCluster request, CancellationToken ct = default)
    {
        // Where it is to run, and where its backups go, must belong to the tenant.
        if (await fleet.GetClusterAsync(tenantId, request.KubernetesClusterId, ct) is null)
        {
            return MongoChange<MongoClusterView>.NotFound;
        }

        if (request.StorageLinkId is { } linkId && await dataServices.GetStorageLinkAsync(tenantId, linkId, ct) is null)
        {
            return MongoChange<MongoClusterView>.NotFound;
        }

        // What the form would have offered, with the form's defaults where nothing was said.
        string name = (request.Name ?? "").Trim();
        string ns = (request.Namespace ?? "").Trim();
        int members = request.Members ?? 3;
        string version = request.MongoVersion?.Trim() ?? "8.3.2";
        string size = request.StorageSize?.Trim() ?? "10Gi";
        int retentionDays = request.RetentionDays ?? 30;
        int maxBackups = request.MaxBackups ?? 20;
        string? schedule = string.IsNullOrWhiteSpace(request.BackupSchedule) ? null : request.BackupSchedule.Trim();

        string? wrong =
            WhyNotANewClusterName(name)
            ?? WhyNotANamespace(ns)
            ?? (members is not (1 or 3 or 5) ? "members is 1, 3 or 5." : null)
            ?? (!MongoVersion().IsMatch(version) ? "mongoVersion is a MongoDB 6, 7 or 8 version, such as 8.3.2 or 8.0." : null)
            ?? (!CnpgStorage.IsValidSize(size) ? $"'{size}' is not a storage size. Use a Kubernetes quantity such as 10Gi." : null)
            ?? (retentionDays is < 1 or > 365 ? "retentionDays is 1 to 365." : null)
            ?? (maxBackups is < 1 or > 200 ? "maxBackups is 1 to 200." : null)
            ?? WhyNotASchedule(schedule)
            ?? (schedule is not null && request.StorageLinkId is null
                ? "backupSchedule needs storageLinkId: a scheduled backup has nowhere to go without a bucket." : null);

        if (wrong is not null)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(request.KubernetesClusterId, ns, name, ct) is { } taken)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Refused, taken, null);
        }

        // The operator runs the cluster; without it the manifest would sit there unread. The
        // service accepts the operator under the same names this does.
        bool operatorInstalled = (await catalog.GetComponentsForClusterAsync(tenantId, request.KubernetesClusterId, ct))
            .Any(c => (c.Name == "mongodb-community-operator" || c.Name == "mongodb-operator"
                    || c.ReleaseName == "mongodb-community-operator" || c.ReleaseName == "mongodb-operator"
                    || c.HelmChartName == "community-operator")
                && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);

        if (!operatorInstalled)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Refused,
                "The MongoDB Community Operator is not installed on this Kubernetes cluster. Install the 'mongodb-community-operator' component first.",
                null);
        }

        return await AttemptAsync(async () =>
        {
            MongoCluster created = await mongo.CreateClusterAsync(
                tenantId, request.KubernetesClusterId, name, ns, members, size, request.StorageLinkId, schedule,
                retentionDays, maxBackups, version, ct);

            return await ViewOfAsync(tenantId, created.Id, ct);
        });
    }

    public async Task<MongoChange<MongoClusterView>> ImportClusterAsync(
        Guid tenantId, Guid kubernetesClusterId, string name, string @namespace, CancellationToken ct = default)
    {
        if (await fleet.GetClusterAsync(tenantId, kubernetesClusterId, ct) is null)
        {
            return MongoChange<MongoClusterView>.NotFound;
        }

        // An adopted cluster keeps the name it has, which Kubernetes already made a label of.
        string trimmedName = (name ?? "").Trim();
        string ns = (@namespace ?? "").Trim();

        if ((WhyNotALabel(trimmedName, "name") ?? WhyNotANamespace(ns)) is { } wrong)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(kubernetesClusterId, ns, trimmedName, ct) is { } taken)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Refused, taken, null);
        }

        // Only EntKube's record is written; nothing on the cluster is touched. An external URI is
        // not taken here: it can carry a password, and the cluster is reached through Kubernetes.
        MongoCluster imported = await mongo.RegisterExistingClusterAsync(tenantId, kubernetesClusterId, trimmedName, ns, null, ct);

        return new MongoChange<MongoClusterView>(MongoOutcome.Done, null, await ViewOfAsync(tenantId, imported.Id, ct));
    }

    public async Task<MongoChange> DeleteClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange.NotFound;
        }

        // An adopted cluster is not EntKube's to delete: it is let go of instead, and runs on.
        if (stored.IsExternal)
        {
            return new MongoChange(MongoOutcome.Refused,
                $"{stored.Name} was adopted, not created by EntKube, so it is unregistered rather than deleted: UnregisterMongoCluster.");
        }

        // ⚠️ The service deletes the resources, swallows any failure, and forgets the cluster all
        // the same. On the page someone sees what happened; here nobody is watching, and a cluster
        // EntKube has no way into would be forgotten while it went on running with its data.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new MongoChange(MongoOutcome.Refused,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so it cannot delete "
                + "it there, only forget it while it kept running. Nothing was changed.");
        }

        return await AttemptAsync(() => mongo.DeleteClusterAsync(tenantId, mongoClusterId, ct));
    }

    public async Task<MongoChange> UnregisterClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange.NotFound;
        }

        // Forgetting is for what EntKube only adopted, as on the page. A cluster it created is
        // deleted, or it would run on with nobody in EntKube knowing it was there.
        if (!stored.IsExternal)
        {
            return new MongoChange(MongoOutcome.Refused,
                $"{stored.Name} was created by EntKube, so it is deleted rather than unregistered: DeleteMongoCluster.");
        }

        // EntKube's own records only; nothing on the cluster is touched, so nothing there can refuse.
        await mongo.UnregisterClusterAsync(tenantId, mongoClusterId, ct);

        return MongoChange.Done;
    }

    // ── Everyday work on a cluster ──

    public async Task<MongoChange> RestartClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, mongoClusterId, ct) is null)
        {
            return MongoChange.NotFound;
        }

        return await AttemptAsync(() => mongo.RestartClusterAsync(tenantId, mongoClusterId, ct));
    }

    public async Task<MongoChange<MongoClusterView>> ResizeClusterAsync(
        Guid tenantId, Guid mongoClusterId, MongoResize resize, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange<MongoClusterView>.NotFound;
        }

        // Resizing re-applies EntKube's whole manifest of the cluster. An adopted cluster's spec was
        // written by someone else, and the manifest would overwrite it.
        if (stored.IsExternal)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Refused,
                $"{stored.Name} was adopted, so its spec is not EntKube's to rewrite. Resize it where it was made.", null);
        }

        // What is not sent stays as it is; an empty value removes that request or limit. The
        // service compares what it is given with what is stored, so it is given the whole of it.
        string? storage = string.IsNullOrWhiteSpace(resize.StorageSize) ? null : resize.StorageSize.Trim();
        string? cpuRequest = Keep(resize.CpuRequest, stored.CpuRequest);
        string? cpuLimit = Keep(resize.CpuLimit, stored.CpuLimit);
        string? memoryRequest = Keep(resize.MemoryRequest, stored.MemoryRequest);
        string? memoryLimit = Keep(resize.MemoryLimit, stored.MemoryLimit);

        string? wrong =
            (storage is not null && !CnpgStorage.IsValidSize(storage)
                ? $"'{storage}' is not a storage size. Use a Kubernetes quantity such as 20Gi." : null)
            ?? WhyNotAQuantity(cpuRequest, "cpuRequest")
            ?? WhyNotAQuantity(cpuLimit, "cpuLimit")
            ?? WhyNotAQuantity(memoryRequest, "memoryRequest")
            ?? WhyNotAQuantity(memoryLimit, "memoryLimit");

        if (wrong is not null)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Invalid, wrong, null);
        }

        // The service refuses a shrink, claims it cannot read, and a class that will not grow,
        // all before it writes anything.
        return await AttemptAsync(async () =>
        {
            await mongo.ResizeClusterAsync(tenantId, mongoClusterId, storage, cpuRequest, cpuLimit, memoryRequest, memoryLimit, ct);

            return await ViewOfAsync(tenantId, mongoClusterId, ct);
        });
    }

    // ── Databases ──

    public async Task<MongoChange<MongoDatabaseView>> CreateDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, string name, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange<MongoDatabaseView>.NotFound;
        }

        string trimmed = (name ?? "").Trim();

        if (MongoNames.WhyNotANewDatabaseName(trimmed) is { } wrong)
        {
            return new MongoChange<MongoDatabaseView>(MongoOutcome.Invalid, wrong, null);
        }

        // EntKube creates an owner as the cluster's admin, whose password it keeps only for the
        // clusters it made.
        if (stored.IsExternal)
        {
            return new MongoChange<MongoDatabaseView>(MongoOutcome.Refused,
                $"{stored.Name} was adopted, and EntKube has no admin password for it to create an owner with. "
                + "Create the database there and record it with RegisterMongoDatabase.", null);
        }

        if (stored.Databases.Any(d => d.Name == trimmed))
        {
            return new MongoChange<MongoDatabaseView>(MongoOutcome.Refused,
                $"{stored.Name} already has a database named '{trimmed}'.", null);
        }

        return await AttemptAsync(async () => View(stored, await mongo.CreateDatabaseAsync(tenantId, mongoClusterId, trimmed, ct)));
    }

    public async Task<MongoChange<MongoDatabaseView>> RegisterDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, string name, string? owner, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange<MongoDatabaseView>.NotFound;
        }

        // A registered database keeps the names it has on the server, however unusual, as long as
        // they can stay inside their quotes in the scripts EntKube will later write about them.
        // Without an owner, the database's own name is its owner, as on the page.
        string trimmed = (name ?? "").Trim();
        string storedOwner = string.IsNullOrWhiteSpace(owner) ? trimmed : owner.Trim();

        string? wrong =
            (MongoNames.WhyNotSafeInScript(trimmed) is { } badName ? $"name: {badName}" : null)
            ?? (MongoNames.WhyNotSafeInScript(storedOwner) is { } badOwner ? $"owner: {badOwner}" : null);

        if (wrong is not null)
        {
            return new MongoChange<MongoDatabaseView>(MongoOutcome.Invalid, wrong, null);
        }

        // On a cluster EntKube made, a database is created, so that its owner and credentials are
        // EntKube's.
        if (!stored.IsExternal)
        {
            return new MongoChange<MongoDatabaseView>(MongoOutcome.Refused,
                $"{stored.Name} was created by EntKube, so its databases are created rather than registered: CreateMongoDatabase.", null);
        }

        if (stored.Databases.Any(d => d.Name == trimmed))
        {
            return new MongoChange<MongoDatabaseView>(MongoOutcome.Refused,
                $"{stored.Name} already has a database named '{trimmed}'.", null);
        }

        // Only EntKube's record is written, after every check above, so there is no refusal left.
        MongoDatabase registered = await mongo.RegisterExternalDatabaseAsync(tenantId, mongoClusterId, trimmed, storedOwner, ct);

        return new MongoChange<MongoDatabaseView>(MongoOutcome.Done, null, View(stored, registered));
    }

    public async Task<MongoChange> DeleteDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null || stored.Databases.All(d => d.Id != databaseId))
        {
            return MongoChange.NotFound;
        }

        // Deleting drops the owner as the cluster's admin, whose password EntKube keeps only for
        // the clusters it made.
        if (stored.IsExternal)
        {
            return new MongoChange(MongoOutcome.Refused,
                $"{stored.Name} was adopted, and EntKube has no admin password for it to drop an owner with. "
                + "UnregisterMongoDatabase lets go of the database and leaves it on the server.");
        }

        return await AttemptAsync(() => mongo.DeleteDatabaseAsync(tenantId, mongoClusterId, databaseId, ct));
    }

    public async Task<MongoChange> UnregisterDatabaseAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null || stored.Databases.All(d => d.Id != databaseId))
        {
            return MongoChange.NotFound;
        }

        // On a cluster EntKube made, forgetting a database would leave its owner able to log in
        // with nobody in EntKube knowing; it is deleted instead.
        if (!stored.IsExternal)
        {
            return new MongoChange(MongoOutcome.Refused,
                $"{stored.Name} was created by EntKube, so its databases are deleted rather than unregistered: DeleteMongoDatabase.");
        }

        // EntKube's own records only; nothing on the server is touched, so nothing there can refuse.
        await mongo.UnregisterDatabaseAsync(tenantId, mongoClusterId, databaseId, ct);

        return MongoChange.Done;
    }

    public async Task<MongoChange> SyncCredentialsAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null || stored.Databases.All(d => d.Id != databaseId))
        {
            return MongoChange.NotFound;
        }

        return await AttemptAsync(() => mongo.SyncDatabaseCredentialsToK8sAsync(tenantId, mongoClusterId, databaseId, ct));
    }

    public async Task<MongoChange> RotatePasswordAsync(
        Guid tenantId, Guid mongoClusterId, Guid databaseId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null || stored.Databases.All(d => d.Id != databaseId))
        {
            return MongoChange.NotFound;
        }

        // The new password is set as the cluster's admin, whose password EntKube keeps only for
        // the clusters it made. An adopted cluster's users were made, and are changed, elsewhere.
        if (stored.IsExternal)
        {
            return new MongoChange(MongoOutcome.Refused,
                $"{stored.Name} was adopted, and EntKube has no admin password for it to change an owner's password with. "
                + "Rotate it where the cluster was made.");
        }

        // The service changes the password in place, so a refusal leaves the old one working, and
        // delivers the new one everywhere the old one was.
        return await AttemptAsync(() => mongo.RotateDatabasePasswordAsync(tenantId, mongoClusterId, databaseId, ct));
    }

    // ── Backups ──

    public async Task<MongoChange<IReadOnlyList<MongoBackupView>>> ListBackupsAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, mongoClusterId, ct) is null)
        {
            return MongoChange<IReadOnlyList<MongoBackupView>>.NotFound;
        }

        // Only the cluster's Jobs say which backups ran and how they ended. When they cannot be
        // read, the answer says so, and is never an empty list that would read as "there are none".
        return await AttemptAsync(async () =>
        {
            List<MongoBackup> backups = await mongo.ListBackupsAsync(tenantId, mongoClusterId, ct);
            IReadOnlyList<MongoBackupView> views = [.. backups.Select(View)];
            return views;
        });
    }

    public async Task<MongoChange<MongoBackupScheduleView>> GetBackupScheduleAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, mongoClusterId, ct) is null)
        {
            return MongoChange<MongoBackupScheduleView>.NotFound;
        }

        // The service never throws here: whatever it could not find or read, it says in plain
        // words as the problem, and that is the answer.
        MongoScheduledBackupStatus status = await mongo.GetScheduledBackupStatusAsync(tenantId, mongoClusterId, ct);

        return new MongoChange<MongoBackupScheduleView>(MongoOutcome.Done, null, new MongoBackupScheduleView(
            status.Exists, status.AppliedSchedule, status.Suspended,
            status.LastScheduleTime, status.LastSuccessfulTime, status.ActiveJobs, status.Problem));
    }

    public async Task<MongoChange<MongoBackupView>> BackUpAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange<MongoBackupView>.NotFound;
        }

        // A backup is uploaded to the cluster's bucket; the page offers no button without one.
        if (stored.StorageLinkId is null)
        {
            return new MongoChange<MongoBackupView>(MongoOutcome.Refused,
                $"{stored.Name} has no backup storage, so there is nowhere to put a backup.", null);
        }

        // The service records the backup only once its Job is on the cluster.
        return await AttemptAsync(async () => View(await mongo.BackupAsync(tenantId, mongoClusterId, ct)));
    }

    public async Task<MongoChange<MongoClusterView>> SetBackupSettingsAsync(
        Guid tenantId, Guid mongoClusterId, string? schedule, int? retentionDays, int? maxBackups, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange<MongoClusterView>.NotFound;
        }

        // What was not sent stays as it is. The service takes the whole set, and a missing
        // schedule there means none, so the stored one is passed on when none was sent; an empty
        // one is a request to stop scheduled backups.
        string? newSchedule = schedule is null ? stored.BackupSchedule : (string.IsNullOrWhiteSpace(schedule) ? null : schedule.Trim());
        int retention = retentionDays ?? stored.RetentionDays;
        int limit = maxBackups ?? stored.MaxBackups;

        string? wrong = (schedule is null ? null : WhyNotASchedule(newSchedule, "schedule"))
            ?? (retention is < 1 or > 365 ? "retentionDays is 1 to 365." : null)
            ?? (limit is < 1 or > 200 ? "maxBackups is 1 to 200." : null);

        if (wrong is not null)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Invalid, wrong, null);
        }

        // A scheduled dump is uploaded to the cluster's bucket. Without one, the schedule could
        // never fire, which the service refuses too, but only as a failure.
        if (newSchedule is not null && stored.StorageLinkId is null)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Refused,
                $"{stored.Name} has no backup storage, so a scheduled backup would have nowhere to go.", null);
        }

        // ⚠️ The service saves first and applies after. On the page a failure in between shows and
        // the next save tries again; here it would leave settings recorded that the cluster never
        // got. So a cluster with backup storage, which the settings are applied to, must be one
        // EntKube can reach before anything is saved.
        if (stored.StorageLinkId is not null && await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new MongoChange<MongoClusterView>(MongoOutcome.Failed,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so the settings "
                + "could not be applied there. Nothing was saved.", null);
        }

        return await AttemptAsync(async () =>
        {
            await mongo.UpdateBackupSettingsAsync(tenantId, mongoClusterId, newSchedule, retention, limit, ct);
            return await ViewOfAsync(tenantId, mongoClusterId, ct);
        });
    }

    public async Task<MongoChange<MongoBackupCleanup>> CleanUpBackupsAsync(
        Guid tenantId, Guid mongoClusterId, CancellationToken ct = default)
    {
        MongoCluster? stored = await FindClusterAsync(tenantId, mongoClusterId, ct);

        if (stored is null)
        {
            return MongoChange<MongoBackupCleanup>.NotFound;
        }

        // The service reads every backup Job of the cluster, keeps the newest completed ones up to
        // the limit, and says so when it cannot read them rather than answering "none removed".
        // The Jobs are EntKube's own on an adopted cluster too, so it is not refused there.
        int limit = stored.MaxBackups > 0 ? stored.MaxBackups : 20;

        return await AttemptAsync(async () =>
            new MongoBackupCleanup(await mongo.CleanupOldBackupsAsync(tenantId, mongoClusterId, ct), limit));
    }

    // ── Bindings ──

    public async Task<MongoChange<MongoBindingAdded>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, Guid databaseId, string secretName, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return MongoChange<MongoBindingAdded>.NotFound;
        }

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        MongoDatabase? database = await db.MongoDatabases.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == databaseId && d.MongoCluster.TenantId == tenantId, ct);

        if (database is null)
        {
            return MongoChange<MongoBindingAdded>.NotFound;
        }

        string secret = (secretName ?? "").Trim();

        if (!SecretName().IsMatch(secret) || secret.Length > 253)
        {
            return new MongoChange<MongoBindingAdded>(MongoOutcome.Invalid,
                "secretName is a Kubernetes Secret name: lower-case letters, digits, '-' and '.', "
                + "starting and ending with a letter or digit.", null);
        }

        // Once per database, and one database per Secret: two databases written into one Secret
        // would overwrite each other's HOST, USERNAME and PASSWORD.
        List<DatabaseBinding> existing = await db.DatabaseBindings.AsNoTracking()
            .Where(b => b.AppDeploymentId == deploymentId)
            .ToListAsync(ct);

        if (existing.Any(b => b.MongoDatabaseId == databaseId))
        {
            return new MongoChange<MongoBindingAdded>(MongoOutcome.Refused,
                "This deployment is already bound to that database.", null);
        }

        if (existing.Any(b => b.KubernetesSecretName == secret))
        {
            return new MongoChange<MongoBindingAdded>(MongoOutcome.Refused,
                $"The deployment's Secret '{secret}' already carries another database's credentials.", null);
        }

        DatabaseBinding added = await mongo.AddMongoDatabaseBindingAsync(tenantId, deploymentId, databaseId, secret, ct);

        // The binding stands. We try to deliver the credentials into the namespace right away, as
        // the page does. If that fails we say what stopped it, and keep the binding.
        string? deliveryError = null;

        try
        {
            await mongo.SyncDatabaseCredentialsToK8sAsync(tenantId, database.MongoClusterId, databaseId, ct);
        }
        catch (Exception failed) when (failed is not OperationCanceledException)
        {
            deliveryError = failed.Message;
        }

        DatabaseBinding stored = await db.DatabaseBindings.AsNoTracking()
            .Include(b => b.MongoDatabase!).ThenInclude(d => d.MongoCluster)
            .SingleAsync(b => b.Id == added.Id, ct);

        return new MongoChange<MongoBindingAdded>(MongoOutcome.Done, null,
            new MongoBindingAdded(View(stored), deliveryError is null, deliveryError));
    }

    public async Task<MongoChange> RemoveBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return MongoChange.NotFound;
        }

        // The deployment's own MongoDB binding, not one named through it.
        await using (DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            bool ours = await db.DatabaseBindings.AnyAsync(
                b => b.Id == bindingId && b.AppDeploymentId == deploymentId && b.MongoDatabaseId != null, ct);

            if (!ours)
            {
                return MongoChange.NotFound;
            }
        }

        // Bindings of every kind are one table, and the Postgres service owns removing them.
        await using (DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            DatabaseBinding binding = await db.DatabaseBindings.SingleAsync(b => b.Id == bindingId, ct);
            db.DatabaseBindings.Remove(binding);
            await db.SaveChangesAsync(ct);
        }

        return MongoChange.Done;
    }

    // ── What every request asks first ──

    private async Task<MongoCluster?> FindClusterAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.MongoClusters.AsNoTracking()
            .Include(c => c.Databases)
            .FirstOrDefaultAsync(c => c.Id == mongoClusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>A MongoDB cluster already of that name in that namespace, said as a refusal; null when free.</summary>
    private async Task<string?> NameTakenAsync(Guid kubernetesClusterId, string ns, string name, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        bool taken = await db.MongoClusters.AnyAsync(
            c => c.KubernetesClusterId == kubernetesClusterId && c.Namespace == ns && c.Name == name, ct);

        return taken ? $"There is already a MongoDB cluster named '{name}' in namespace '{ns}' on that Kubernetes cluster." : null;
    }

    private async Task<Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary>> KubernetesClustersAsync(Guid tenantId, CancellationToken ct)
        => (await fleet.GetClustersAsync(tenantId, ct)).ToDictionary(c => c.Id);

    private async Task<MongoClusterView> ViewOfAsync(Guid tenantId, Guid mongoClusterId, CancellationToken ct)
    {
        MongoCluster stored = await FindClusterAsync(tenantId, mongoClusterId, ct)
            ?? throw new InvalidOperationException("The cluster was recorded and then could not be read back.");

        return View(stored, await KubernetesClustersAsync(tenantId, ct));
    }

    /// <summary>
    /// The service's answer, or its refusal. It says no by throwing <see cref="InvalidOperationException"/>
    /// with the reason (no kubeconfig, a cluster that will not answer, storage that cannot grow,
    /// MongoDB's own refusal), and by then every check of ours has passed, so the reason is the
    /// caller's to read.
    /// </summary>
    private static async Task<MongoChange<T>> AttemptAsync<T>(Func<Task<T>> act) where T : class
    {
        try
        {
            return new MongoChange<T>(MongoOutcome.Done, null, await act());
        }
        catch (InvalidOperationException refused)
        {
            return new MongoChange<T>(MongoOutcome.Failed, refused.Message, null);
        }
    }

    private static async Task<MongoChange> AttemptAsync(Func<Task> act)
    {
        try
        {
            await act();
            return MongoChange.Done;
        }
        catch (InvalidOperationException refused)
        {
            return new MongoChange(MongoOutcome.Failed, refused.Message);
        }
    }

    // ── Names and quantities ──

    /// <summary>Not sent keeps what is stored; an empty value removes it.</summary>
    private static string? Keep(string? sent, string? stored)
        => sent is null ? stored : (string.IsNullOrWhiteSpace(sent) ? null : sent.Trim());

    private static string? WhyNotANewClusterName(string name)
        => name.Length > MaxNewClusterNameLength
            ? $"name is at most {MaxNewClusterNameLength} characters, so the Jobs EntKube names after it still fit."
            : WhyNotALabel(name, "name");

    /// <summary>
    /// A cluster name becomes the replica set's Service and pod names, which Kubernetes holds to a
    /// DNS label that starts with a letter.
    /// </summary>
    private static string? WhyNotALabel(string value, string field)
        => value.Length is > 0 and <= 63 && ServiceLabel().IsMatch(value)
            ? null
            : $"{field} is lower-case letters, digits and '-', starting with a letter and ending with a letter or digit, at most 63 characters.";

    private static string? WhyNotANamespace(string ns)
        => ns.Length is > 0 and <= 63 && NamespaceLabel().IsMatch(ns)
            ? null
            : "namespace is lower-case letters, digits and '-', starting and ending with a letter or digit, at most 63 characters.";

    /// <summary>
    /// The schedule becomes a CronJob's, written into its manifest between quotes. So it is five
    /// fields, or six with seconds first as the page writes them, each made of what cron accepts.
    /// </summary>
    private static string? WhyNotASchedule(string? schedule, string field = "backupSchedule")
    {
        if (schedule is null)
        {
            return null;
        }

        string[] fields = schedule.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return fields.Length is 5 or 6 && fields.All(f => CronField().IsMatch(f))
            ? null
            : $"{field} is a cron of five fields, or six with seconds first: '0 2 * * *' is 02:00 every day.";
    }

    private static string? WhyNotAQuantity(string? value, string field)
        => value is null || Quantity().IsMatch(value)
            ? null
            : $"{field} is a Kubernetes quantity, such as 500m or 2 for CPU and 512Mi or 4Gi for memory.";

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex ServiceLabel();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NamespaceLabel();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex SecretName();

    /// <summary>A MongoDB version EntKube runs: 6, 7 or 8, with a minor and an optional patch.</summary>
    [GeneratedRegex(@"^[678]\.[0-9]{1,2}(\.[0-9]{1,2})?$")]
    private static partial Regex MongoVersion();

    [GeneratedRegex(@"^[0-9A-Za-z*/,?#LW-]+$")]
    private static partial Regex CronField();

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?(m|k|M|G|T|P|E|Ki|Mi|Gi|Ti|Pi|Ei)?$")]
    private static partial Regex Quantity();

    // ── Views: the entities never leave this class ──

    private static MongoClusterView View(MongoCluster c, Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes)
    {
        kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k);

        // ⚠️ Never c.ExternalUri: it can carry a password.
        return new MongoClusterView(
            c.Id, c.Name, c.Namespace,
            c.KubernetesClusterId, k?.Name ?? "", k?.EnvironmentId ?? Guid.Empty, k?.EnvironmentName ?? "",
            c.MongoVersion, c.Members, c.StorageSize,
            c.CpuRequest, c.CpuLimit, c.MemoryRequest, c.MemoryLimit,
            c.StorageLinkId, c.StorageLinkId is not null, c.BackupSchedule, c.RetentionDays, c.MaxBackups,
            c.IsExternal, c.Status.ToString(), c.LastError, c.Databases.Count, c.CreatedAt);
    }

    private static MongoBackupView View(MongoBackup b)
        => new(b.Id, b.Name, b.Type.ToString(), b.Status.ToString(), b.StartedAt, b.CompletedAt);

    private static IReadOnlyList<MongoDatabaseView> Databases(MongoCluster cluster)
        => [.. cluster.Databases.OrderBy(d => d.Name, StringComparer.Ordinal).Select(d => View(cluster, d))];

    private static MongoDatabaseView View(MongoCluster cluster, MongoDatabase d)
        => new(d.Id, d.Name, d.Owner, d.Status.ToString(), $"{cluster.Name}-{d.Name}-credentials", d.CreatedAt);

    private static MongoBindingView View(DatabaseBinding b)
        => new(b.Id, b.MongoDatabaseId!.Value, b.MongoDatabase!.Name, b.MongoDatabase.MongoClusterId,
            b.MongoDatabase.MongoCluster.Name, b.KubernetesSecretName, b.SyncEnabled, b.LastSyncedAt, b.CreatedAt);

    private static MongoLiveState Live(EntKube.Web.Services.MongoClusterDetail d)
        => new(d.Phase, d.Message, d.ReadyMembers, d.Version,
            [.. d.Pods.Select(p => new MongoPodView(p.Name, p.Status, p.Ready, p.Node, p.StartTime, p.Restarts))]);
}
