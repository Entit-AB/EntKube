using System.Text;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.Upgrades;

/// <summary>What the operator asked for on one row of the upgrade report.</summary>
public sealed record ComponentUpgradeRequest
{
    public required Guid TenantId { get; init; }
    public required Guid ComponentId { get; init; }

    /// <summary>Chart version to move to. Null keeps the version already recorded (a re-apply).</summary>
    public string? TargetChartVersion { get; init; }

    /// <summary>
    /// Permission to take blocked workloads to zero replicas for the duration of the
    /// upgrade. Without it, an upgrade that needs downtime is refused rather than hung.
    /// </summary>
    public bool AllowScaleDown { get; init; }

    /// <summary>Skip Helm's --wait — for repair paths that must not block a page render.</summary>
    public bool NoWait { get; init; }

    /// <summary>
    /// Whether an apply is one that is not walked back by applying again, and so takes the
    /// permission's top level rather than the everyday one: it takes a workload to zero replicas
    /// (the operator accepted the downtime), or it moves the chart across a major version, which
    /// expects breaking changes and migrates data forward only.
    /// </summary>
    public static bool TakesTopLevel(bool allowScaleDown, string? installedVersion, string? targetVersion) =>
        allowScaleDown || SemVer.IsMajorJump(installedVersion, targetVersion);
}

/// <summary>Result of one upgrade attempt, with the whole transcript for the output pane.</summary>
public sealed record ComponentUpgradeOutcome
{
    public required bool Success { get; init; }
    public required string Output { get; init; }

    /// <summary>Set when the upgrade never started (validation, refused downtime).</summary>
    public string? Error { get; init; }

    /// <summary>The version the component is now pinned to.</summary>
    public string? AppliedVersion { get; init; }

    /// <summary>
    /// True when the upgrade was never started — the component was not found or was busy, or it
    /// needs downtime nobody accepted — so nothing on the cluster or the component changed. False
    /// when it got as far as the cluster and failed there. A caller with no page in front of it
    /// (the API) answers the two differently: the first is a request to change and send again, the
    /// second a release that may be part-way through a change.
    /// </summary>
    public bool Refusal { get; init; }

    public static ComponentUpgradeOutcome Refused(string error) =>
        new() { Success = false, Output = "", Error = error, Refusal = true };
}

/// <summary>
/// Runs an upgrade for one installed component from start to finish, so the fleet
/// upgrade report can act on a finding instead of only linking to the cluster.
///
/// The sequence is: pin the component to the target chart version, ask
/// <see cref="ReleaseVolumeGuard"/> what cannot roll in place, take those workloads down,
/// run the ordinary component apply through <see cref="ComponentInstallOrchestrator"/> —
/// the same path a manual install uses, so every component-specific hook still runs — and
/// then bring the workloads back whatever the outcome.
///
/// The restore is in a finally block on purpose: a failed or cancelled upgrade that left a
/// component at zero replicas would turn "the upgrade did not apply" into an outage.
/// </summary>
public class ComponentUpgradeRunner(
    IDbContextFactory<CatalogDbContext> dbFactory,
    ComponentLifecycleService lifecycleService,
    ComponentInstallOrchestrator orchestrator,
    ReleaseVolumeGuard volumeGuard,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusterAccess,
    ILogger<ComponentUpgradeRunner> logger)
{
    public async Task<ComponentUpgradeOutcome> UpgradeAsync(
        ComponentUpgradeRequest request, CancellationToken ct = default)
    {
        ClusterComponent? component;
        await using (CatalogDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            component = await db.ClusterComponents
                .Include(c => c.Cluster)
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == request.ComponentId
                    && c.Cluster.TenantId == request.TenantId, ct);
        }

        if (component is null)
            return ComponentUpgradeOutcome.Refused("Component not found in this tenant.");

        if (component.Status is ComponentStatus.Installing or ComponentStatus.Uninstalling)
            return ComponentUpgradeOutcome.Refused(
                $"'{component.Name}' has an operation in progress. Wait for it to finish.");

        // The credential stays inside the seam: this runner hands the volume guard a client, not a
        // kubeconfig, which is what let the guard stop writing one to disk.
        EntKube.Web.Services.Clusters.IClusterClient? cluster =
            await clusterAccess.ForAsync(request.TenantId, component.ClusterId, ct);

        if (cluster is null)
            return ComponentUpgradeOutcome.Refused(
                $"Cluster '{component.Cluster.Name}' is not this tenant's, or has no kubeconfig configured.");

        bool wasInstalled = component.Status == ComponentStatus.Installed;

        // Read before anything is changed, to tell an upgrade helm refused from one that went wrong
        // part-way. Only for a component that has something to go back to.
        int? revisionBefore = wasInstalled ? await ReadRevisionAsync(cluster, component, ct) : null;

        StringBuilder log = new();
        string version = request.TargetChartVersion ?? component.HelmChartVersion ?? "latest";

        log.AppendLine($"Upgrading {component.Name} on {component.Cluster.Name} "
            + $"({component.HelmChartVersion ?? "unversioned"} → {version}).");
        log.AppendLine();

        VolumePreflight preflight = await volumeGuard.InspectAsync(request.TenantId, request.ComponentId, ct);

        // What the operator approved, named once and carried into the audit row behind every scale.
        string release = $"{component.Name} {version}";

        foreach (string warning in preflight.Warnings)
            log.AppendLine($"NOTE: {warning}");

        if (preflight.Error is not null)
            log.AppendLine($"NOTE: volume check could not run — {preflight.Error}");

        if (preflight.RequiresScaleDown && !request.AllowScaleDown)
        {
            return new ComponentUpgradeOutcome
            {
                Success = false,
                Output = log.ToString(),
                Error = $"{DescribeBlocked(preflight)} cannot be rolled in place on this cluster and would leave "
                    + "the upgrade stuck on a Multi-Attach error. Re-run the upgrade with downtime accepted.",
                AppliedVersion = component.HelmChartVersion,
                Refusal = true,
            };
        }

        // Helm builds the command from the component's *stored* chart version, so without
        // repinning first an upgrade re-runs `--version <current>` and changes nothing.
        // Only once the upgrade is going ahead: pinned before the downtime check, a refused upgrade
        // left the component on the version it refused, and the next plain Apply ran that upgrade.
        if (!string.IsNullOrWhiteSpace(request.TargetChartVersion)
            && !string.Equals(request.TargetChartVersion, component.HelmChartVersion, StringComparison.Ordinal))
        {
            await lifecycleService.UpdateConfigurationAsync(
                request.TenantId, request.ComponentId, helmValues: null, chartVersion: request.TargetChartVersion, ct: ct);
        }

        IReadOnlyList<BlockedWorkload> blocked = preflight.Blocked;
        bool scaledDown = false;

        bool success = false;
        string? error = null;
        string appliedVersion = component.HelmChartVersion ?? version;

        try
        {
            if (blocked.Count > 0)
            {
                log.AppendLine("--- Scale down (volumes cannot be shared between old and new pods) ---");
                HelmExecutionResult down = await volumeGuard.ScaleDownAsync(cluster, release, blocked, ct);
                scaledDown = true;
                log.AppendLine(down.Output);
                log.AppendLine();

                if (!down.Success)
                {
                    // Upgrading over a workload that would not drain reproduces exactly the
                    // hang we are here to avoid, so stop while the restore can still undo it.
                    error = "Could not take the blocked workloads down cleanly; the upgrade was not started.";
                }
            }

            if (error is null)
            {
                log.AppendLine("--- Helm upgrade ---");

                HelmExecutionResult result = await orchestrator.ApplyAsync(
                    request.TenantId, request.ComponentId,
                    new ComponentApplyOptions { IsUpgrade = wasInstalled, NoWait = request.NoWait }, ct);

                log.AppendLine(result.Output);

                success = result.Success;
                appliedVersion = version;
                error = result.Success ? null : "The Helm upgrade failed — see the output below.";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Upgrade of component {ComponentId} failed", request.ComponentId);
            log.AppendLine($"ERROR: {ex.Message}");
            error = ex.Message;
        }
        finally
        {
            // Always before returning: a component left at zero replicas turns "the upgrade
            // did not apply" into an outage. Also mandatory on success — Helm's three-way
            // merge omits an unchanged replica count from its patch, so it would leave our
            // zero in place.
            if (scaledDown)
            {
                log.AppendLine();
                log.AppendLine("--- Scale up ---");
                try
                {
                    HelmExecutionResult up = await volumeGuard.RestoreAsync(cluster, release, blocked, ct);
                    log.AppendLine(up.Output);

                    if (!up.Success)
                    {
                        success = false;
                        error ??= "The upgrade applied but a workload did not come back up — see the output below.";
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to scale {Component} back up after an upgrade", component.Name);
                    log.AppendLine($"ERROR: could not scale the workloads back up — {ex.Message}. "
                        + "They are still at zero replicas and need attention.");
                    success = false;
                    error ??= "The workloads could not be scaled back up — see the output below.";
                }
            }
        }

        // Helm records a revision before it changes anything, so the same revision afterwards means the
        // release is exactly what it was — a chart that refused to render, a guard that refused to start.
        // With a new revision the release may be half-way to the new chart, and its pin has to stay.
        if (!success && revisionBefore is not null
            && await ReadRevisionAsync(cluster, component, CancellationToken.None) == revisionBefore)
        {
            await lifecycleService.RestoreAfterUnstartedUpgradeAsync(
                request.TenantId, request.ComponentId, component.HelmChartVersion, log.ToString(), CancellationToken.None);

            appliedVersion = component.HelmChartVersion ?? version;
            log.AppendLine();
            log.AppendLine($"The release was not changed. {component.Name} is still running "
                + $"{component.HelmChartVersion ?? "its previous version"}.");
        }

        return new ComponentUpgradeOutcome
        {
            Success = success,
            Output = log.ToString(),
            Error = error,
            AppliedVersion = appliedVersion,
        };
    }

    /// <summary>
    /// The newest revision helm has recorded for the component's release, or null when there is none or
    /// it cannot be read — in which case nothing is concluded from it.
    /// </summary>
    private async Task<int?> ReadRevisionAsync(
        EntKube.Web.Services.Clusters.IClusterClient cluster, ClusterComponent component, CancellationToken ct)
    {
        if (component.ComponentType is "Manifest" or "ManifestUrl") return null;

        try
        {
            string json = await cluster.GetJsonAsync(
                "secrets", component.Namespace ?? "default",
                $"owner=helm,name={component.ReleaseName ?? component.Name}", ct);

            using JsonDocument doc = JsonDocument.Parse(json);

            return doc.RootElement.GetProperty("items").EnumerateArray()
                .Select(s => s.GetProperty("metadata").GetProperty("labels"))
                .Select(l => l.TryGetProperty("version", out JsonElement v)
                    && int.TryParse(v.GetString(), out int revision) ? (int?)revision : null)
                .Max();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the helm revision of {Component}", component.Name);
            return null;
        }
    }

    private static string DescribeBlocked(VolumePreflight preflight) =>
        preflight.Blocked.Count == 1
            ? $"Deployment/{preflight.Blocked[0].Name}"
            : $"{preflight.Blocked.Count} workloads";
}
