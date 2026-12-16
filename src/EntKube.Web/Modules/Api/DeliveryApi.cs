using EntKube.Contracts.Delivery;
using EntKube.Web.Data.Modules;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using ContractDeploymentType = EntKube.Contracts.Delivery.DeploymentType;
using ContractHealthStatus = EntKube.Contracts.Delivery.HealthStatus;
using ContractSyncStatus = EntKube.Contracts.Delivery.SyncStatus;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Delivery's implementation of <see cref="IDeliveryApi"/>, over its own module context.
///
/// <para>Tenancy reaches apps through their customer, which is why every projection here
/// goes <c>App.Customer.TenantId</c> rather than taking a tenant column at face value.
/// Getting that wrong is how one customer's deployments would show up under another.</para>
/// </summary>
public sealed class DeliveryApi(IDbContextFactory<DeliveryDbContext> dbFactory) : IDeliveryApi
{
    public async Task<AppSummary?> GetAppAsync(Guid tenantId, Guid appId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await ScopedApps(db, tenantId).Where(a => a.Id == appId).Select(ToApp).FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<AppSummary>> GetAppsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await ScopedApps(db, tenantId).Select(ToApp).ToListAsync(ct);
    }

    public async Task<DeploymentSummary?> GetDeploymentAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Row? row = await ScopedDeployments(db, tenantId)
            .Where(d => d.Id == deploymentId).Select(ToRow).FirstOrDefaultAsync(ct);

        return row is null ? null : ToDeployment(row);
    }

    public async Task<IReadOnlyList<DeploymentSummary>> GetDeploymentsForTenantAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return (await ScopedDeployments(db, tenantId).Select(ToRow).ToListAsync(ct))
            .Select(ToDeployment).ToList();
    }

    public async Task<IReadOnlyList<AppEnvironmentLink>> GetAppEnvironmentsAsync(
        Guid tenantId, Guid appId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // A blank column is no lock. (The page would copy a blank into its namespace field; there is
        // no namespace called "", so this reads it as the absence it is.)
        return await db.AppEnvironments.AsNoTracking()
            .Where(e => e.AppId == appId && e.App.Customer.TenantId == tenantId)
            .Select(e => new AppEnvironmentLink(
                e.EnvironmentId, string.IsNullOrWhiteSpace(e.Namespace) ? null : e.Namespace))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DeploymentSummary>> GetDeploymentsForAppEnvironmentAsync(
        Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return (await ScopedDeployments(db, tenantId)
            .Where(d => d.AppId == appId && d.EnvironmentId == environmentId)
            .Select(ToRow).ToListAsync(ct))
            .Select(ToDeployment).ToList();
    }

    public async Task<IReadOnlyList<Guid>> GetAllowedCacheClusterIdsAsync(
        Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.AppAllowedCaches.AsNoTracking()
            .Where(a => a.AppId == appId
                && a.EnvironmentId == environmentId
                && a.App.Customer.TenantId == tenantId)
            .Select(a => a.RedisClusterId)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DeploymentSummary>> GetDeploymentsForClusterAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return (await ScopedDeployments(db, tenantId)
            .Where(d => d.ClusterId == clusterId).Select(ToRow).ToListAsync(ct))
            .Select(ToDeployment).ToList();
    }

    /// <summary>
    /// The tenant's most recent watched releases. The predicate walks rollout → deployment → app →
    /// customer, which is the reason the public API had been querying this table itself.
    /// </summary>
    public async Task<IReadOnlyList<RolloutSummary>> GetRolloutsAsync(
        Guid tenantId, int limit = 100, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // Same shape as ToRow/ToDeployment below and for the same reason: the row carries the
        // ENTITY enum and the mapping to the contract's copy happens in memory. Casting an enum
        // inside the expression is what produced the Cost page's 22P02 — see
        // project_enum_storage_casts / §4.0.1. This one is stored as an int rather than a string,
        // so the cast would not throw; it would just make the next string-stored enum here a
        // silent wrong answer, which is worse.
        var rows = await db.DeploymentRollouts
            .AsNoTracking()
            .Where(r => r.Deployment.App.Customer.TenantId == tenantId)
            .OrderByDescending(r => r.StartedAt)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(r => new
            {
                r.Id,
                AppName = r.Deployment.App.Name,
                DeploymentName = r.Deployment.Name,
                EnvironmentName = r.Deployment.Environment.Name,
                ClusterName = r.Deployment.Cluster.Name,
                r.Status,
                r.StartedAt,
                r.FinishedAt,
                r.Verdict,
                r.TriggeredBy,
            })
            .ToListAsync(ct);

        return [.. rows.Select(r => new RolloutSummary(
            r.Id, r.AppName, r.DeploymentName, r.EnvironmentName, r.ClusterName,
            ToVerdictStatus(r.Status), r.StartedAt, r.FinishedAt, r.Verdict, r.TriggeredBy))];
    }

    /// <summary>
    /// Delivery's rollout status as the contract's. Explicit rather than a cast: the two enums
    /// agree today and <c>ApiRolloutStatusTests</c> keeps them agreeing, but the public API
    /// serialises the name, so a silent renumbering must not become a silent relabelling.
    /// </summary>
    private static RolloutVerdictStatus ToVerdictStatus(Data.DeploymentRolloutStatus status)
        => status switch
        {
            Data.DeploymentRolloutStatus.Watching => RolloutVerdictStatus.Watching,
            Data.DeploymentRolloutStatus.Promoted => RolloutVerdictStatus.Promoted,
            Data.DeploymentRolloutStatus.RolledBack => RolloutVerdictStatus.RolledBack,
            Data.DeploymentRolloutStatus.Alerted => RolloutVerdictStatus.Alerted,
            Data.DeploymentRolloutStatus.Inconclusive => RolloutVerdictStatus.Inconclusive,
            Data.DeploymentRolloutStatus.RollbackFailed => RolloutVerdictStatus.RollbackFailed,
            Data.DeploymentRolloutStatus.Superseded => RolloutVerdictStatus.Superseded,
            _ => RolloutVerdictStatus.Watching,
        };

    public async Task<IReadOnlyList<DeploymentHealthSample>> GetHealthSamplesAsync(
        Guid tenantId, IReadOnlyCollection<Guid> deploymentIds, DateTime from,
        DateTime? to = null, CancellationToken ct = default)
    {
        if (deploymentIds.Count == 0) return [];

        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // The tenant predicate is the deployment's, reached the way every other read here reaches
        // it — so a deployment id from another tenant contributes no samples rather than throwing.
        // The table's only index is (DeploymentId, SnapshotAt), which is exactly this shape.
        IQueryable<Data.DeploymentHealthSnapshot> q = db.DeploymentHealthSnapshots
            .AsNoTracking()
            .Where(s => deploymentIds.Contains(s.DeploymentId)
                && s.Deployment.App.Customer.TenantId == tenantId
                && s.SnapshotAt >= from);

        if (to is DateTime upper)
        {
            q = q.Where(s => s.SnapshotAt < upper);
        }

        // Entity enum in, contract enum out, cast IN MEMORY after materialising — the same
        // convention ToDeployment uses for this exact pair below, and for the same reason: these
        // are string-stored columns, so a cast inside the expression becomes
        // CAST('Healthy' AS integer) on Postgres and a silent 0 on SQLite.
        var rows = await q
            .OrderBy(s => s.SnapshotAt)
            .Select(s => new { s.DeploymentId, s.HealthStatus, s.SnapshotAt })
            .ToListAsync(ct);

        return [.. rows.Select(r => new DeploymentHealthSample(
            r.DeploymentId, (ContractHealthStatus)(int)r.HealthStatus, r.SnapshotAt))];
    }

    public async Task<IReadOnlyList<DeploymentHealthRatio>> GetHealthRatiosAsync(
        Guid tenantId, IReadOnlyCollection<Guid> deploymentIds, DateTime from,
        DateTime? to = null, CancellationToken ct = default)
    {
        if (deploymentIds.Count == 0) return [];

        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // Same predicate and same index as GetHealthSamplesAsync — (DeploymentId, SnapshotAt) —
        // so this is the identical scan with the aggregate left in the database.
        IQueryable<Data.DeploymentHealthSnapshot> q = db.DeploymentHealthSnapshots
            .AsNoTracking()
            .Where(s => deploymentIds.Contains(s.DeploymentId)
                && s.Deployment.App.Customer.TenantId == tenantId
                && s.SnapshotAt >= from);

        if (to is DateTime upper)
        {
            q = q.Where(s => s.SnapshotAt < upper);
        }

        // The conditional count translates to COUNT(CASE WHEN "HealthStatus" = 'Healthy' THEN 1
        // END), so the whole aggregate stays in the database — which is the entire point of this
        // method over GetHealthSamplesAsync.
        //
        // ⚠️ A note against the obvious worry, because it was checked rather than assumed: the
        // string-stored-enum trap recorded on Delivery_carries_the_enums_rather_than_casting_them
        // does NOT apply to this comparison. That bug is a PROJECTION converting to a different
        // enum type — `(ContractHealthStatus)(int)r.HealthStatus` inside a Select, which EF emits
        // as CAST("HealthStatus" AS integer): 22P02 on PostgreSQL, a silent 0 on SQLite. Here the
        // comparison is against a constant of the SAME enum, and EF folds `(int)x == (int)const`
        // back to `= 'Healthy'`: both spellings were compiled and ToQueryString returned byte-
        // identical SQL. Writing the value comparison is still the right habit, but it is a habit
        // and not a fix, and claiming otherwise would leave a false reason for the next reader.
        var rows = await q
            .GroupBy(s => s.DeploymentId)
            .Select(g => new
            {
                DeploymentId = g.Key,
                Total = g.Count(),
                Healthy = g.Count(s => s.HealthStatus == Data.HealthStatus.Healthy),
            })
            .ToListAsync(ct);

        return [.. rows.Select(r => new DeploymentHealthRatio(r.DeploymentId, r.Healthy, r.Total))];
    }

    private static IQueryable<Data.App> ScopedApps(DeliveryDbContext db, Guid tenantId)
        => db.Apps.AsNoTracking().Where(a => a.Customer.TenantId == tenantId);

    public async Task<IReadOnlyList<string>> GetTenantNamespacesOnClusterAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        var deployments = await ScopedDeployments(db, tenantId)
            .Where(d => d.ClusterId == clusterId)
            .Select(d => new { d.AppId, d.EnvironmentId, d.Namespace })
            .ToListAsync(ct);

        if (deployments.Count == 0)
        {
            return [];
        }

        // Only the app/environment pairs that actually deploy here. The hand-written version
        // loaded every AppEnvironment row belonging to every app in the tenant and then looked up
        // a handful of them; the result is identical because nothing outside these pairs can be
        // consulted below.
        HashSet<Guid> appIds = [.. deployments.Select(d => d.AppId)];

        Dictionary<(Guid, Guid), string?> locked = (await db.AppEnvironments
                .AsNoTracking()
                .Where(ae => appIds.Contains(ae.AppId))
                .Select(ae => new { ae.AppId, ae.EnvironmentId, ae.Namespace })
                .ToListAsync(ct))
            .ToDictionary(x => (x.AppId, x.EnvironmentId), x => x.Namespace);

        return
        [
            .. deployments
                .Select(d =>
                    locked.TryGetValue((d.AppId, d.EnvironmentId), out string? pinned)
                    && !string.IsNullOrWhiteSpace(pinned)
                        ? pinned!
                        : d.Namespace)
                .Where(ns => !string.IsNullOrWhiteSpace(ns))
                .Select(ns => ns!)
                .Distinct()
                .Order()
        ];
    }

    public async Task<IReadOnlyList<PolicyEnforcementScope>> GetPolicyEnforcementScopesAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // First, the tenant's own deployments on this cluster — the tenant filter is the first
        // thing in the query, and nothing after it widens the question.

        List<DeploymentPlace> deployments = await ScopedDeployments(db, tenantId)
            .Where(d => d.ClusterId == clusterId)
            .Select(d => new DeploymentPlace(d.AppId, d.EnvironmentId, d.Environment.Name, d.Namespace))
            .ToListAsync(ct);

        if (deployments.Count == 0)
        {
            return [];
        }

        // An apply writes to the namespace governance has locked the app to, when there is one,
        // and to the deployment's own otherwise. The answer has to resolve it the same way, or it
        // would name a namespace the apply does not write to.

        HashSet<Guid> appIds = [.. deployments.Select(d => d.AppId)];

        Dictionary<(Guid, Guid), string?> locked = (await db.AppEnvironments
                .AsNoTracking()
                .Where(ae => appIds.Contains(ae.AppId))
                .Select(ae => new LockedNamespace(ae.AppId, ae.EnvironmentId, ae.Namespace))
                .ToListAsync(ct))
            .ToDictionary(x => (x.AppId, x.EnvironmentId), x => x.Namespace);

        // Then what each of those environments has enabled, under the name the policy has on a
        // cluster. A custom policy has no built-in name and is not part of this answer.

        HashSet<Guid> environmentIds = [.. deployments.Select(d => d.EnvironmentId)];

        List<EnabledPolicy> enabled = await db.KyvernoPolicies
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId && environmentIds.Contains(p.EnvironmentId))
            .Select(p => new EnabledPolicy(p.EnvironmentId, p.PolicyType))
            .ToListAsync(ct);

        ILookup<Guid, string> namesByEnvironment = enabled
            .Select(p => (p.EnvironmentId, Name: p.PolicyType == Data.KyvernoPolicyType.RestrictClusterRbac
                ? Services.KyvernoPolicyService.ClusterRbacPolicyName
                : Services.KyvernoCelPolicyBuilder.NameOf(p.PolicyType)))
            .Where(p => p.Name is not null)
            .ToLookup(p => p.EnvironmentId, p => p.Name!);

        return
        [
            .. deployments
                .Select(d => (d.EnvironmentId, d.EnvironmentName,
                    Namespace: locked.TryGetValue((d.AppId, d.EnvironmentId), out string? pinned)
                               && !string.IsNullOrWhiteSpace(pinned)
                        ? pinned
                        : d.Namespace))
                .Where(d => !string.IsNullOrWhiteSpace(d.Namespace))
                .DistinctBy(d => (d.EnvironmentId, d.Namespace))
                .OrderBy(d => d.EnvironmentName, StringComparer.Ordinal)
                .ThenBy(d => d.Namespace, StringComparer.Ordinal)
                .Select(d => new PolicyEnforcementScope(
                    d.EnvironmentId, d.EnvironmentName, d.Namespace!,
                    [.. namesByEnvironment[d.EnvironmentId].Distinct().Order(StringComparer.Ordinal)])),
        ];
    }

    // ── What a deployment is made of ──

    public async Task<DeploymentSource?> GetDeploymentSourceAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // The deployment is found through its app's customer, or not at all: the summary the list
        // routes give, and the row its source is read from.
        Row? row = await ScopedDeployments(db, tenantId)
            .Where(d => d.Id == deploymentId).Select(ToRow).FirstOrDefaultAsync(ct);

        Data.AppDeployment? deployment = row is null
            ? null
            : await ScopedDeployments(db, tenantId).FirstOrDefaultAsync(d => d.Id == deploymentId, ct);

        if (row is null || deployment is null)
        {
            return null;
        }

        // The manifests are read through the same tenant path rather than by deployment id alone,
        // so this read stands on its own even if the check above is ever moved.
        List<ManifestSource> manifests = await db.DeploymentManifests.AsNoTracking()
            .Where(m => m.DeploymentId == deploymentId && m.Deployment.App.Customer.TenantId == tenantId)
            .OrderBy(m => m.SortOrder).ThenBy(m => m.Name)
            .Select(m => new ManifestSource(m.Id, m.Kind, m.Name, m.SortOrder, m.YamlContent))
            .ToListAsync(ct);

        return new DeploymentSource(
            ToDeployment(row),
            IsChart(deployment.Type) ? HelmOf(deployment) : null,
            IsGit(deployment.Type) ? GitOf(deployment) : null,
            manifests);
    }

    public async Task<IReadOnlyList<DeploymentResourceSummary>?> GetDeploymentResourcesAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // "Not this tenant's" is a 404, not an empty list — an empty list would say the deployment
        // exists and runs nothing.
        if (!await ScopedDeployments(db, tenantId).AnyAsync(d => d.Id == deploymentId, ct))
        {
            return null;
        }

        // The entity enums come out of the database and are mapped in memory — see Row for why a
        // cast inside the query is a Postgres error and a silent zero on SQLite.
        List<ResourceRow> rows = await db.DeploymentResources.AsNoTracking()
            .Where(r => r.DeploymentId == deploymentId && r.Deployment.App.Customer.TenantId == tenantId)
            .Select(r => new ResourceRow(
                r.Id, r.Group, r.Version, r.Kind, r.Name, r.Namespace,
                r.SyncStatus, r.HealthStatus, r.StatusMessage, r.ParentResourceId))
            .ToListAsync(ct);

        return
        [
            .. rows
                .OrderBy(r => r.Kind, StringComparer.Ordinal)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .Select(r => new DeploymentResourceSummary(
                    r.Id, r.Group, r.Version, r.Kind, r.Name, r.Namespace,
                    (ContractSyncStatus)(int)r.SyncStatus, (ContractHealthStatus)(int)r.HealthStatus,
                    r.StatusMessage, r.ParentResourceId)),
        ];
    }

    public async Task<SourceEdit<HelmSource>> SetHelmChartAsync(
        Guid tenantId, Guid deploymentId, string? repoUrl, string? chartName, string version,
        CancellationToken ct = default)
    {
        // A chart is released at a version; a blank one would be stored and then fail at the next
        // sync, far from the edit that caused it.
        if (string.IsNullOrWhiteSpace(version))
        {
            return SourceEdit<HelmSource>.Invalid("A chart version is required.");
        }

        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Data.AppDeployment? deployment = await TrackedDeploymentAsync(db, tenantId, deploymentId, ct);

        if (deployment is null)
        {
            return SourceEdit<HelmSource>.NotFound;
        }

        // Only a chart pulled from a repository has a version of its own. A chart kept in Git is
        // versioned by the Git revision, so a version set here would be stored and never used.
        if (deployment.Type != Data.DeploymentType.HelmChart)
        {
            return SourceEdit<HelmSource>.WrongKind(
                $"This is a {deployment.Type} deployment; only a HelmChart deployment has a chart version to set. "
                + (deployment.Type == Data.DeploymentType.GitHelm
                    ? "A GitHelm chart is versioned by its Git revision: change that with SetDeploymentGitSource."
                    : "It deploys no chart."));
        }

        HelmSource previous = HelmOf(deployment);

        deployment.HelmChartVersion = version.Trim();

        if (!string.IsNullOrWhiteSpace(repoUrl))
        {
            deployment.HelmRepoUrl = repoUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(chartName))
        {
            deployment.HelmChartName = chartName.Trim();
        }

        await db.SaveChangesAsync(ct);
        return SourceEdit<HelmSource>.Changed(previous, HelmOf(deployment));
    }

    public async Task<SourceEdit<HelmSource>> SetHelmValuesAsync(
        Guid tenantId, Guid deploymentId, string values, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Data.AppDeployment? deployment = await TrackedDeploymentAsync(db, tenantId, deploymentId, ct);

        if (deployment is null)
        {
            return SourceEdit<HelmSource>.NotFound;
        }

        // A Git chart's values are read from the repository at every Git sync, so an edit here
        // would be overwritten without anyone being told.
        if (deployment.Type != Data.DeploymentType.HelmChart)
        {
            return SourceEdit<HelmSource>.WrongKind(
                $"This is a {deployment.Type} deployment; only a HelmChart deployment's values are kept here. "
                + (deployment.Type == Data.DeploymentType.GitHelm
                    ? "A GitHelm chart's values come from Git and the next Git sync would overwrite them: change them in the repository."
                    : "It deploys no chart."));
        }

        HelmSource previous = HelmOf(deployment);

        deployment.HelmValues = values;

        await db.SaveChangesAsync(ct);
        return SourceEdit<HelmSource>.Changed(previous, HelmOf(deployment));
    }

    public async Task<SourceEdit<GitSource>> SetGitSourceAsync(
        Guid tenantId, Guid deploymentId, string? url, string? path, string? revision, bool? autoSync,
        CancellationToken ct = default)
    {
        // A repository is required for a Git deployment to sync at all. Path and revision may be
        // blank: the repository's root and its default branch.
        if (url is not null && string.IsNullOrWhiteSpace(url))
        {
            return SourceEdit<GitSource>.Invalid("A Git deployment needs a repository URL; leave url out to keep the current one.");
        }

        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Data.AppDeployment? deployment = await TrackedDeploymentAsync(db, tenantId, deploymentId, ct);

        if (deployment is null)
        {
            return SourceEdit<GitSource>.NotFound;
        }

        if (!IsGit(deployment.Type))
        {
            return SourceEdit<GitSource>.WrongKind(
                $"This is a {deployment.Type} deployment, which is not synced from Git.");
        }

        GitSource previous = GitOf(deployment);

        if (url is not null)
        {
            deployment.GitUrl = url.Trim();
        }

        if (path is not null)
        {
            deployment.GitPath = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        }

        if (revision is not null)
        {
            deployment.GitRevision = string.IsNullOrWhiteSpace(revision) ? null : revision.Trim();
        }

        if (autoSync is bool sync)
        {
            deployment.GitAutoSync = sync;
        }

        // What was last synced described the old source. Forgetting it makes the next Git sync
        // fetch and apply rather than decide it is already current — the deployment page does the same.
        deployment.GitLastSyncedCommit = null;
        deployment.GitLastSyncedAt = null;

        await db.SaveChangesAsync(ct);
        return SourceEdit<GitSource>.Changed(previous, GitOf(deployment));
    }

    public async Task<SourceEdit<ManifestSource>> SetManifestAsync(
        Guid tenantId, Guid deploymentId, Guid manifestId, string yaml, CancellationToken ct = default)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // Found only under the deployment named AND through that deployment's tenant. Without the
        // first clause the deployment in the path would be decoration, and the tenant check would
        // be checking some other deployment than the one whose manifest changes.
        Data.DeploymentManifest? manifest = await db.DeploymentManifests
            .Include(m => m.Deployment)
            .FirstOrDefaultAsync(m => m.Id == manifestId
                && m.DeploymentId == deploymentId
                && m.Deployment.App.Customer.TenantId == tenantId, ct);

        if (manifest is null)
        {
            return SourceEdit<ManifestSource>.NotFound;
        }

        // A Git deployment's manifests are rewritten from the repository at every Git sync.
        if (manifest.Deployment.Type is not (Data.DeploymentType.Yaml or Data.DeploymentType.Manual))
        {
            return SourceEdit<ManifestSource>.WrongKind(
                $"This is a {manifest.Deployment.Type} deployment; only a Yaml or Manual deployment's manifests are kept here. "
                + (IsGit(manifest.Deployment.Type)
                    ? "Its manifests come from Git and the next Git sync would overwrite them: change them in the repository."
                    : "It has no manifests of its own."));
        }

        ManifestSource previous = ManifestOf(manifest);

        manifest.YamlContent = yaml;
        manifest.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return SourceEdit<ManifestSource>.Changed(previous, ManifestOf(manifest));
    }

    /// <summary>A resource as the database hands it over, carrying the entity enums.</summary>
    private sealed record ResourceRow(
        Guid Id,
        string Group,
        string Version,
        string Kind,
        string Name,
        string? Namespace,
        Data.SyncStatus SyncStatus,
        Data.HealthStatus HealthStatus,
        string? StatusMessage,
        Guid? ParentResourceId);

    /// <summary>A deployment to change, found tenant-first and tracked so the change can be saved.</summary>
    private static Task<Data.AppDeployment?> TrackedDeploymentAsync(
        DeliveryDbContext db, Guid tenantId, Guid deploymentId, CancellationToken ct) =>
        db.AppDeployments.FirstOrDefaultAsync(
            d => d.Id == deploymentId && d.App.Customer.TenantId == tenantId, ct);

    private static bool IsChart(Data.DeploymentType type) =>
        type is Data.DeploymentType.HelmChart or Data.DeploymentType.GitHelm;

    private static bool IsGit(Data.DeploymentType type) =>
        type is Data.DeploymentType.GitYaml or Data.DeploymentType.GitHelm or Data.DeploymentType.GitAppOfApps;

    private static HelmSource HelmOf(Data.AppDeployment d) =>
        new(d.HelmRepoUrl, d.HelmChartName, d.HelmChartVersion, d.HelmValues);

    private static GitSource GitOf(Data.AppDeployment d) =>
        new(d.GitUrl, d.GitPath, d.GitRevision, d.GitAutoSync, d.GitLastSyncedCommit, d.GitLastSyncedAt);

    private static ManifestSource ManifestOf(Data.DeploymentManifest m) =>
        new(m.Id, m.Kind, m.Name, m.SortOrder, m.YamlContent);

    private sealed record DeploymentPlace(Guid AppId, Guid EnvironmentId, string EnvironmentName, string? Namespace);

    private sealed record LockedNamespace(Guid AppId, Guid EnvironmentId, string? Namespace);

    private sealed record EnabledPolicy(Guid EnvironmentId, Data.KyvernoPolicyType PolicyType);

    private static IQueryable<Data.AppDeployment> ScopedDeployments(DeliveryDbContext db, Guid tenantId)
        => db.AppDeployments.AsNoTracking().Where(d => d.App.Customer.TenantId == tenantId);

    /// <summary>Applied after any filter — see CatalogApi for why the order matters.</summary>
    private static readonly Expression<Func<Data.App, AppSummary>> ToApp =
        a => new AppSummary(
            a.Id, a.Customer.TenantId, a.CustomerId, a.Customer.Name, a.Name, a.Namespace);

    /// <summary>
    /// The deployment row as the database hands it over, carrying the <em>entity</em> enums.
    ///
    /// <para><b>Why this intermediate exists.</b> The projection used to build
    /// <see cref="DeploymentSummary"/> directly with <c>(ContractDeploymentType)(int)d.Type</c>, and
    /// <c>Type</c>, <c>SyncStatus</c> and <c>HealthStatus</c> are all persisted as <b>text</b>
    /// (<c>HasConversion&lt;string&gt;()</c> in <c>DeliveryModel</c>). Inside an
    /// <see cref="Expression"/> that cast is not a C# cast — it becomes
    /// <c>CAST("Type" AS integer)</c> in SQL, which PostgreSQL rejects outright:
    /// <c>22P02: invalid input syntax for type integer: "HelmChart"</c>. That is the error the cost
    /// report raised the first time anything called this contract.</para>
    ///
    /// <para>⚠️ <b>On SQLite the same cast silently returns 0</b>, so every deployment came back as
    /// <c>Manual</c> with status <c>0</c> and no error at all — which is why the unit tests passed
    /// while the feature was broken. A projection that casts an enum has to be split like this: the
    /// database converts text to the entity enum (it owns the converter), and the contract enum is
    /// mapped afterwards, in memory, where a cast means what it says.</para>
    /// </summary>
    private sealed record Row(
        Guid Id,
        Guid TenantId,
        Guid AppId,
        string AppName,
        Guid EnvironmentId,
        string EnvironmentName,
        Guid ClusterId,
        string ClusterName,
        string Name,
        Data.DeploymentType Type,
        string Namespace,
        Data.SyncStatus SyncStatus,
        Data.HealthStatus HealthStatus,
        string? StatusMessage,
        DateTime? LastSyncedAt,
        bool IsManaged);

    private static readonly Expression<Func<Data.AppDeployment, Row>> ToRow =
        d => new Row(
            d.Id,
            d.App.Customer.TenantId,
            d.AppId,
            d.App.Name,
            d.EnvironmentId,
            d.Environment.Name,
            d.ClusterId,
            d.Cluster.Name,
            d.Name,
            d.Type,
            d.Namespace,
            d.SyncStatus,
            d.HealthStatus,
            d.StatusMessage,
            d.LastSyncedAt,
            d.IsManaged);

    /// <summary>
    /// Entity enums to contract enums, by ordinal — which is only sound while the two declarations
    /// agree member for member, so <c>ModuleApiTests</c> checks that they do rather than trusting it.
    /// </summary>
    private static DeploymentSummary ToDeployment(Row r) => new(
        r.Id,
        r.TenantId,
        r.AppId,
        r.AppName,
        r.EnvironmentId,
        r.EnvironmentName,
        r.ClusterId,
        r.ClusterName,
        r.Name,
        (ContractDeploymentType)(int)r.Type,
        r.Namespace,
        (ContractSyncStatus)(int)r.SyncStatus,
        (ContractHealthStatus)(int)r.HealthStatus,
        r.StatusMessage,
        r.LastSyncedAt,
        r.IsManaged);
}
