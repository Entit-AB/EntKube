using EntKube.Contracts.Catalog;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.Upgrades;
using Microsoft.EntityFrameworkCore;
using ComponentStatus = EntKube.Web.Data.ComponentStatus;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Catalog's implementation of <see cref="IComponentOperations"/>: the cluster page's component
/// actions, for a caller with no page.
///
/// <para>It decides nothing about Helm. Applying goes through <see cref="ComponentUpgradeRunner"/>
/// and installing and uninstalling through <see cref="ComponentInstallOrchestrator"/> — the paths the
/// page and the fleet upgrade report already use — so every component-specific hook runs exactly as
/// it does there. What it adds is the questions the page asks with its buttons and its permission
/// levels: is this component the tenant's and on this cluster, is it busy, does this change need the
/// top level, can it be added without the page's form.</para>
/// </summary>
public sealed class ComponentOperationsApi(
    IDbContextFactory<CatalogDbContext> dbFactory,
    ComponentLifecycleService lifecycle,
    ComponentInstallOrchestrator orchestrator,
    ComponentUpgradeRunner runner) : IComponentOperations
{
    /// <summary>
    /// Stores new values and/or a new chart version. Nothing reaches the cluster until the next apply.
    /// </summary>
    public async Task<ComponentValuesEdit> SetValuesAsync(
        Guid tenantId, Guid clusterId, Guid componentId, string? helmValues, string? chartVersion,
        CancellationToken ct = default)
    {
        string? version = string.IsNullOrWhiteSpace(chartVersion) ? null : chartVersion.Trim();

        // A request that changes nothing is a mistake worth saying, not an answer of "done".
        if (helmValues is null && version is null)
        {
            return ComponentValuesEdit.Invalid("Send the values, a chartVersion, or both.");
        }

        ClusterComponent? component = await FindAsync(tenantId, clusterId, componentId, ct);

        if (component is null)
        {
            return ComponentValuesEdit.NotFound();
        }

        // Mid-operation, the install or uninstall running now would record its outcome over the top
        // of whatever is stored, and the caller could not tell which values ran.
        if (Busy(component) is string busy)
        {
            return ComponentValuesEdit.Refused(busy);
        }

        // A version a major away is the first half of a major upgrade, which the page keeps at the top
        // level. Storing it here would let the next everyday apply carry it out.
        if (SemVer.IsMajorJump(component.HelmChartVersion, version))
        {
            return ComponentValuesEdit.Refused(AcrossAMajor(component, version!));
        }

        ComponentValues previous = new(component.HelmChartVersion, component.HelmValues);

        ClusterComponent saved = await lifecycle.UpdateConfigurationAsync(
            tenantId, componentId, helmValues: helmValues, chartVersion: version, ct: ct);

        return ComponentValuesEdit.Changed(previous, new ComponentValues(saved.HelmChartVersion, saved.HelmValues));
    }

    /// <summary>
    /// Applies a component that has run before — a values change, a re-apply, an upgrade — through
    /// the upgrade runner, which pins the version, takes down what cannot roll in place when that was
    /// accepted, and brings it back up whatever happens.
    /// </summary>
    public async Task<ComponentRun> ApplyAsync(
        Guid tenantId, Guid clusterId, Guid componentId, string? chartVersion, ApplyLatitude latitude,
        CancellationToken ct = default)
    {
        string? version = string.IsNullOrWhiteSpace(chartVersion) ? null : chartVersion.Trim();
        ClusterComponent? component = await FindAsync(tenantId, clusterId, componentId, ct);

        if (component is null)
        {
            return ComponentRun.NotFound();
        }

        // A component that has never run has nothing to apply to: running it is an install, and an
        // install is the top level. Its route retries a registered component, so the caller is sent there.
        if (!HasRun(component))
        {
            return ComponentRun.Refused(
                $"'{component.Name}' has never been installed, so there is nothing to apply. Install it with "
                + "InstallComponent and its catalog key — that also retries an install that failed.", component.Id);
        }

        // The runner pins and applies whatever it is handed. A move across a major version is refused
        // here, before it is pinned, unless the caller came by the route that allows it.
        if (!latitude.AcrossMajorVersion && SemVer.IsMajorJump(component.HelmChartVersion, version))
        {
            return ComponentRun.Refused(AcrossAMajor(component, version!), component.Id);
        }

        ComponentUpgradeOutcome outcome = await runner.UpgradeAsync(new ComponentUpgradeRequest
        {
            TenantId = tenantId,
            ComponentId = componentId,
            TargetChartVersion = version,
            AllowScaleDown = latitude.Downtime,
        }, ct);

        // A refusal changed nothing and gets the runner's reason. The everyday route cannot accept
        // downtime, so a refusal for it also names the route that can.
        if (outcome.Refusal)
        {
            string why = outcome.Error ?? "The apply was not started.";

            if (!latitude.Downtime && why.Contains("downtime", StringComparison.OrdinalIgnoreCase))
            {
                why += " Accepting downtime is ApplyBreakingComponentChange's, with allowDowntime.";
            }

            return new ComponentRun(ComponentOutcome.Refused, why, outcome.Output, component.Id, outcome.AppliedVersion);
        }

        return new ComponentRun(
            outcome.Success ? ComponentOutcome.Done : ComponentOutcome.Failed,
            outcome.Success ? null : outcome.Error ?? "The apply failed — see the output.",
            outcome.Output, component.Id, outcome.AppliedVersion);
    }

    /// <summary>
    /// Adds a catalog component to a cluster and installs it — or, for one already registered that has
    /// never run, installs it again, which is how a failed install is retried.
    /// </summary>
    public async Task<ComponentRun> InstallAsync(
        Guid tenantId, Guid clusterId, ComponentInstallRequest request, CancellationToken ct = default)
    {
        // An unknown key is a wrong request; a retired one is a known component no longer offered.
        CatalogEntry? entry = ComponentCatalog.GetByKey(request.CatalogKey ?? "");

        if (entry is null)
        {
            return ComponentRun.Invalid($"'{request.CatalogKey}' is not in the catalog. ListCatalog lists what is.");
        }

        List<ClusterComponent>? onCluster = await ComponentsOnClusterAsync(tenantId, clusterId, ct);

        if (onCluster is null)
        {
            return ComponentRun.NotFound();
        }

        ClusterComponent? existing = onCluster.FirstOrDefault(c =>
            ComponentCatalog.IsComponentMatch(c.Name, entry, c.HelmChartName, c.ReleaseName));

        if (existing is not null)
        {
            return await RetryInstallAsync(tenantId, existing, request, ct);
        }

        // From here the component is new. The page's form does setup of its own for some components,
        // which an API install would skip and leave the component broken.
        if (entry.WhyOnlyThePageCanAdd() is string pageOnly)
        {
            return ComponentRun.Refused(pageOnly);
        }

        // The page warns about missing dependencies and installs anyway; a caller with nobody watching
        // the warning is stopped, with the components to add first.
        DependencyCheckResult dependencies = ComponentCatalog.CheckDependencies(
            entry, ComponentCatalog.ResolveInstalledKeys(onCluster.Select(c => (c.Name, c.HelmChartName, c.ReleaseName))));

        if (!dependencies.IsSatisfied)
        {
            return ComponentRun.Refused(DescribeMissing(entry, dependencies));
        }

        // Registered as the page registers it — the catalog's chart and defaults — with the caller's
        // values, namespace, release name and version in place of the defaults they chose to send.
        ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
        registration.HelmValues = request.HelmValues ?? entry.StartingValues();
        registration.Namespace = Blank(request.Namespace) ?? registration.Namespace;
        registration.ReleaseName = Blank(request.ReleaseName) ?? registration.ReleaseName;
        registration.HelmChartVersion = Blank(request.ChartVersion) ?? registration.HelmChartVersion;

        ClusterComponent created = await lifecycle.RegisterComponentAsync(tenantId, clusterId, registration, ct);

        return await RunInstallAsync(tenantId, created.Id, ct);
    }

    /// <summary>
    /// Uninstalls a component through the orchestrator's sequence, which records the outcome on it.
    /// </summary>
    public async Task<ComponentRun> UninstallAsync(
        Guid tenantId, Guid clusterId, Guid componentId, CancellationToken ct = default)
    {
        ClusterComponent? component = await FindAsync(tenantId, clusterId, componentId, ct);

        if (component is null)
        {
            return ComponentRun.NotFound();
        }

        // Asked here rather than left to the orchestrator's exception, so "nothing to do" is told
        // apart from a failure without reading an exception's message.
        if (component.Status == ComponentStatus.NotInstalled)
        {
            return ComponentRun.Refused($"'{component.Name}' is not installed, so there is nothing to uninstall.", component.Id);
        }

        if (Busy(component) is string busy)
        {
            return ComponentRun.Refused(busy, component.Id);
        }

        HelmExecutionResult result = await orchestrator.UninstallAsync(tenantId, componentId, ct);

        return new ComponentRun(
            result.Success ? ComponentOutcome.Done : ComponentOutcome.Failed,
            result.Success ? null : FirstLines(result.Output),
            result.Output, component.Id, component.HelmChartVersion);
    }

    /// <summary>
    /// A component that is already on the cluster. One that has never run is installed again with
    /// whatever the caller sent — the retry of a failed install. One that has run is refused: it is
    /// there, and changing it is an apply.
    /// </summary>
    private async Task<ComponentRun> RetryInstallAsync(
        Guid tenantId, ClusterComponent existing, ComponentInstallRequest request, CancellationToken ct)
    {
        if (HasRun(existing))
        {
            return ComponentRun.Refused(
                $"'{existing.Name}' is already installed on this cluster (component {existing.Id}). "
                + "Change it with SetComponentValues and ApplyComponent.", existing.Id);
        }

        if (Busy(existing) is string busy)
        {
            return ComponentRun.Refused(busy, existing.Id);
        }

        // Never installed, so its namespace and release name may still change: there is no release
        // yet for a change to orphan.
        if (request.HelmValues is not null || Blank(request.Namespace) is not null
            || Blank(request.ReleaseName) is not null || Blank(request.ChartVersion) is not null)
        {
            await lifecycle.UpdateConfigurationAsync(
                tenantId, existing.Id,
                helmValues: request.HelmValues,
                chartVersion: Blank(request.ChartVersion),
                componentNamespace: Blank(request.Namespace),
                releaseName: Blank(request.ReleaseName),
                ct: ct);
        }

        return await RunInstallAsync(tenantId, existing.Id, ct);
    }

    /// <summary>
    /// Runs the orchestrator's install for a registered component. A validation refusal from it comes
    /// as an exception and changed nothing; Helm's own failure comes as a result and is recorded.
    /// </summary>
    private async Task<ComponentRun> RunInstallAsync(Guid tenantId, Guid componentId, CancellationToken ct)
    {
        HelmExecutionResult result;

        try
        {
            result = await orchestrator.InstallAsync(tenantId, componentId, ct);
        }
        catch (InvalidOperationException refused)
        {
            return ComponentRun.Refused(refused.Message, componentId);
        }

        // The version it ended on, read back: the install may have been retried with a new one.
        ClusterComponent? after = await FindByIdAsync(tenantId, componentId, ct);

        return new ComponentRun(
            result.Success ? ComponentOutcome.Done : ComponentOutcome.Failed,
            result.Success ? null : FirstLines(result.Output),
            result.Output, componentId, after?.HelmChartVersion);
    }

    /// <summary>
    /// The component, when it is this tenant's and on this cluster. The cluster is part of the
    /// address: under any other cluster the same id is not found.
    /// </summary>
    private async Task<ClusterComponent?> FindAsync(Guid tenantId, Guid clusterId, Guid componentId, CancellationToken ct)
    {
        await using CatalogDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ClusterComponents.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == componentId && c.ClusterId == clusterId && c.Cluster.TenantId == tenantId, ct);
    }

    private async Task<ClusterComponent?> FindByIdAsync(Guid tenantId, Guid componentId, CancellationToken ct)
    {
        await using CatalogDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ClusterComponents.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct);
    }

    /// <summary>Everything on the cluster, or null when the cluster is not this tenant's.</summary>
    private async Task<List<ClusterComponent>?> ComponentsOnClusterAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        await using CatalogDbContext db = await dbFactory.CreateDbContextAsync(ct);

        if (!await db.KubernetesClusters.AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct))
        {
            return null;
        }

        return await db.ClusterComponents.AsNoTracking().Where(c => c.ClusterId == clusterId).ToListAsync(ct);
    }

    /// <summary>
    /// Whether the component has run on the cluster: installed now, or failed after having been
    /// installed before. A first install that failed has not — there is no release to apply to.
    /// </summary>
    private static bool HasRun(ClusterComponent component) =>
        component.Status == ComponentStatus.Installed || component.InstalledAt is not null;

    private static string? Busy(ClusterComponent component) =>
        component.Status is ComponentStatus.Installing or ComponentStatus.Uninstalling
            ? $"'{component.Name}' has an operation in progress ({component.Status}). Wait for it to finish."
            : null;

    private static string AcrossAMajor(ClusterComponent component, string version) =>
        $"Moving '{component.Name}' from {component.HelmChartVersion} to {version} crosses a major version, which "
        + "expects breaking changes and migrates data forward only. That is ApplyBreakingComponentChange's to do, "
        + "with the chartVersion.";

    private static string DescribeMissing(CatalogEntry entry, DependencyCheckResult dependencies)
    {
        List<string> missing = [.. dependencies.MissingDependencies];
        missing.AddRange(dependencies.MissingOneOfRequirements.Select(r => $"one of {string.Join(", ", r.Options)}"));

        return $"'{entry.Key}' needs {string.Join("; ", missing)} on the cluster first. Add those, then add this.";
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The head of a long transcript, for the one-line reason; the whole of it goes with it.</summary>
    private static string FirstLines(string output)
    {
        string trimmed = output.Trim();

        return trimmed.Length <= 600 ? trimmed : trimmed[..600] + " …";
    }
}
