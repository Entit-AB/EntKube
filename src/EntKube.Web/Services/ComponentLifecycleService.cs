using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BCrypt.Net;
using EntKube.Web.Data;
using EntKube.Web.Services.Telemetry;
using k8s;
using k8s.Models;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Input model for registering a new component on a cluster.
/// Captures all the Helm chart details needed for lifecycle management.
/// </summary>
public class ComponentRegistration
{
    public required string Name { get; set; }
    public required string ComponentType { get; set; }
    public string? Namespace { get; set; }
    public string? HelmRepoUrl { get; set; }
    public string? HelmChartName { get; set; }
    public string? HelmChartVersion { get; set; }
    public string? ReleaseName { get; set; }
    public string? HelmValues { get; set; }
    public string? Configuration { get; set; }
}

/// <summary>
/// Describes a Helm CLI command that can be executed against a cluster.
/// Built by the lifecycle service and executed by the UI or a background worker.
/// This separation keeps the data layer testable without needing the helm binary.
/// </summary>
public class HelmCommand
{
    public required string Operation { get; set; }
    public required string ReleaseName { get; set; }
    public string? ChartReference { get; set; }
    public string? Namespace { get; set; }
    public string? RepoUrl { get; set; }
    public string? Version { get; set; }
    public bool HasValues { get; set; }
    public string? ValuesYaml { get; set; }
    /// <summary>For kubectl-apply-url: the remote manifest URL passed directly to kubectl apply -f.</summary>
    public string? ManifestUrl { get; set; }
    /// <summary>For kubectl-apply-url: the catalog's corrections to that manifest, applied with it.</summary>
    public IReadOnlyList<ManifestPatch> ManifestPatches { get; set; } = [];
    /// <summary>When true, skips --wait so Helm returns immediately after applying values.</summary>
    public bool NoWait { get; set; }
    /// <summary>Helm --wait timeout (Go duration, e.g. "10m0s"). Heavier components can extend it.</summary>
    public string Timeout { get; set; } = "10m0s";
    /// <summary>
    /// The pod security level the namespace must enforce for this component's pods to be admitted,
    /// from <see cref="CatalogEntry.PodSecurity"/>. Null leaves the namespace as the cluster made it.
    /// </summary>
    public string? NamespacePodSecurity { get; set; }
}

/// <summary>
/// An apply that could not be prepared because EntKube could not ask the cluster whether its own monitor for the
/// component stands, which decides whether the chart's own monitor goes to helm (see
/// <c>ComponentLifecycleService.KeycloakChartMonitorGoesAsync</c>). Nothing has been handed to helm when this is
/// thrown. Its own type so the install flow can end the component Failed on it, as it does a helm that failed,
/// without catching every other refusal that is meant to reach the person who pressed the button.
/// </summary>
public sealed class MonitorHandoverUnknownException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    /// <summary>The sentence every one of these starts with, and why.</summary>
    public static string Say(string component, string why)
        => $"EntKube could not ask the cluster whether its own monitor for '{component}' stands, "
           + $"so nothing was handed to helm: {why}";
}

/// <summary>
/// Manages the full lifecycle of cluster components — registration, configuration,
/// install preparation, result tracking, and uninstall. The service handles the
/// data/state side of lifecycle management; actual Helm CLI execution is delegated
/// to the caller (UI or background worker) using the HelmCommand objects.
///
/// Lifecycle flow:
/// 1. RegisterComponentAsync    → creates component with NotInstalled status
/// 2. UpdateConfigurationAsync  → sets/updates Helm values, version, etc.
/// 3. PrepareInstallAsync       → validates and transitions to Installing
/// 4. ExecuteHelmAsync          → runs the actual helm command against the cluster
/// 5. MarkInstallResultAsync    → records success (Installed) or failure (Failed)
/// 6. PrepareUninstallAsync     → transitions to Uninstalling
/// 7. ExecuteHelmAsync          → runs helm uninstall
/// 8. MarkUninstallResultAsync  → removes or resets the component
/// </summary>
public class ComponentLifecycleService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    VaultService vaultService,
    KeycloakService keycloakService,
    IngestTokenService ingestTokens,
    EntKubeTelemetryService entKubeTelemetry,
    IConfiguration configuration,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusterClients,
    ILogger<ComponentLifecycleService> logger,
    // Optional, and last, so the existing positional constructions keep compiling. Safe to be
    // absent: BeginOperation only ever suppresses the second and later questions of one action,
    // never a refusal — so a null gate means more dialogs, never fewer.
    EntKube.Web.Services.ClusterChanges.IClusterChangeGate? gate = null)
{
    /// <summary>
    /// OCI registries this process has already logged helm in to. The login persists in helm's config for
    /// the life of the container, so it is worth doing once rather than per install.
    ///
    /// Concurrent, not a plain HashSet: two components can install at the same moment, and a set mutated
    /// from both would corrupt rather than merely duplicate work.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> LoggedInRegistries = new();

    /// <summary>
    /// Registers a new component on a cluster. The component starts in NotInstalled
    /// status — it's just a record of what should be deployed, not yet deployed.
    /// Think of this as adding a line item to a deployment plan.
    /// </summary>
    /// <param name="tenantId">
    /// Whose cluster. Registering a component is the row the installer then acts on, so writing
    /// one against a stranger's cluster queues software for their machines.
    /// </param>
    public async Task<ClusterComponent> RegisterComponentAsync(
        Guid tenantId, Guid clusterId, ComponentRegistration registration,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        if (!await db.KubernetesClusters.AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct))
        {
            throw new InvalidOperationException("That cluster does not belong to this tenant.");
        }

        // Check that no component with this name already exists on the cluster.

        bool exists = await db.ClusterComponents
            .AnyAsync(c => c.ClusterId == clusterId && c.Name == registration.Name, ct);

        if (exists)
        {
            throw new InvalidOperationException(
                $"A component named '{registration.Name}' already exists on this cluster.");
        }

        // Create the component with all the Helm details filled in.
        // ReleaseName defaults to the component name if not specified — this is
        // the name Helm will use for the release on the cluster.

        ClusterComponent component = new()
        {
            Id = Guid.NewGuid(),
            ClusterId = clusterId,
            Name = registration.Name,
            ComponentType = registration.ComponentType,
            Namespace = registration.Namespace,
            HelmRepoUrl = registration.HelmRepoUrl,
            HelmChartName = registration.HelmChartName,
            HelmChartVersion = registration.HelmChartVersion,
            ReleaseName = registration.ReleaseName ?? registration.Name,
            HelmValues = registration.HelmValues,
            Configuration = registration.Configuration,
            Status = ComponentStatus.NotInstalled
        };

        db.ClusterComponents.Add(component);
        await db.SaveChangesAsync(ct);
        return component;
    }

    /// <summary>
    /// Updates the configuration of an existing component. This can be done
    /// before initial install or to prepare an upgrade of an already-installed
    /// component. Changes to values or version take effect on the next install/upgrade.
    /// </summary>
    /// <param name="tenantId">
    /// Whose component. ⚠️ <c>ClusterComponent</c> has no <c>TenantId</c>, so every predicate
    /// here runs <c>c.Cluster.TenantId</c>. Helm values are arbitrary chart input — image,
    /// replicas, mounted secrets — so writing them into a stranger's component is remote control
    /// of what their next install or upgrade deploys.
    /// </param>
    public async Task<ClusterComponent> UpdateConfigurationAsync(
        Guid tenantId, Guid componentId, string? helmValues, string? chartVersion = null,
        string? helmRepoUrl = null, string? configuration = null,
        string? componentNamespace = null, string? releaseName = null,
        string? chartName = null,
        CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        // Update only the fields that were provided.

        if (helmValues is not null)
        {
            component.HelmValues = helmValues;
        }

        if (chartVersion is not null)
        {
            component.HelmChartVersion = chartVersion;
        }

        if (helmRepoUrl is not null)
        {
            component.HelmRepoUrl = helmRepoUrl;
        }

        // Swapping the chart of an installed release is a normal helm upgrade — unlike the
        // namespace/name below, it does not change which release is being managed.
        if (chartName is not null)
        {
            component.HelmChartName = chartName;
        }

        if (configuration is not null)
        {
            component.Configuration = configuration;
        }

        // Namespace + release name are the release's identity to Helm. Repointing them on an
        // installed component would not move anything: the next apply would install a *second*
        // release under the new identity and leave the original running, unreferenced and no
        // longer manageable from here. Uninstalling first is the only safe order.
        if (componentNamespace is not null && !string.Equals(componentNamespace, component.Namespace, StringComparison.Ordinal))
        {
            RequireNotInstalled(component, "namespace");
            component.Namespace = componentNamespace;
        }

        if (releaseName is not null && !string.Equals(releaseName, component.ReleaseName, StringComparison.Ordinal))
        {
            RequireNotInstalled(component, "release name");
            component.ReleaseName = releaseName;
        }

        await db.SaveChangesAsync(ct);
        return component;
    }

    private static void RequireNotInstalled(ClusterComponent component, string field)
    {
        if (component.Status == ComponentStatus.Installed)
        {
            throw new InvalidOperationException(
                $"The {field} cannot be changed while '{component.Name}' is installed — Helm identifies a release " +
                $"by its namespace and name, so this would orphan the running release instead of moving it. " +
                $"Uninstall it first, then change the {field} and install again.");
        }
    }

    /// <summary>
    /// Validates that a component is ready to install and transitions it to
    /// Installing status. This is the gatekeeper — if the component doesn't
    /// have the minimum required info (chart name, namespace), we reject early
    /// rather than failing mid-install.
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task<ClusterComponent> PrepareInstallAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default) =>
        await PrepareApplyAsync(tenantId, componentId, allowInstalled: false, ct);

    /// <summary>
    /// Same gatekeeping as <see cref="PrepareInstallAsync"/> but for a release that is
    /// already installed: an in-place `helm upgrade` is exactly the same command, so the
    /// only difference is that Installed is an acceptable starting state.
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task<ClusterComponent> PrepareUpgradeAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default) =>
        await PrepareApplyAsync(tenantId, componentId, allowInstalled: true, ct);

    private async Task<ClusterComponent> PrepareApplyAsync(
        Guid tenantId, Guid componentId, bool allowInstalled, CancellationToken ct)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        // Only NotInstalled or Failed components can be installed.
        // If it's already installed, the user should use upgrade instead.

        if (component.Status == ComponentStatus.Installed && !allowInstalled)
        {
            throw new InvalidOperationException(
                "Component is already installed. Use upgrade to reconfigure.");
        }

        if (component.Status is ComponentStatus.Installing or ComponentStatus.Uninstalling)
        {
            throw new InvalidOperationException(
                "Component has an operation in progress. Wait for it to complete.");
        }

        // ComponentInstallOrchestrator settles these before getting here: it re-tracks them, or turns
        // them back into a catalog install once the cluster stops providing them. Reaching this line
        // with one means a path skipped that, and a helm install here would fight the cluster's server.
        if (component.ComponentType == ClusterProvidedComponents.ComponentType)
        {
            throw new InvalidOperationException(
                $"'{component.Name}' is provided by the cluster, not installed by EntKube, so it cannot be "
                + "installed or upgraded from here.");
        }

        // Validate minimum required fields.
        // ManifestUrl uses HelmRepoUrl as the URL; Manifest uses HelmValues as raw YAML.
        // Only HelmChart type requires a chart name.

        if (component.ComponentType != "ManifestUrl" && component.ComponentType != "Manifest"
            && string.IsNullOrWhiteSpace(component.HelmChartName))
        {
            throw new InvalidOperationException(
                "Helm chart name is required. Configure the component before installing.");
        }

        // Transition to Installing — the caller should now execute the Helm command.

        component.Status = ComponentStatus.Installing;
        component.LastError = null;
        await db.SaveChangesAsync(ct);
        return component;
    }

    /// <summary>
    /// Records the result of a Helm install/upgrade operation. Called by the
    /// UI or worker after executing the Helm command against the cluster.
    /// On success, marks as Installed with a timestamp. On failure, marks as
    /// Failed with the error message so the user can diagnose and retry.
    /// </summary>
    /// <param name="tenantId">
    /// Whose component. This is what the installer writes back, so an unscoped call could mark a
    /// stranger's failed install as succeeded — and the error text is their install output.
    /// </param>
    public async Task<ClusterComponent> MarkInstallResultAsync(
        Guid tenantId, Guid componentId, bool success, string? error = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        if (success)
        {
            component.Status = ComponentStatus.Installed;
            component.InstalledAt = DateTime.UtcNow;
            component.LastError = null;
        }
        else
        {
            component.Status = ComponentStatus.Failed;
            component.LastError = error;
        }

        await db.SaveChangesAsync(ct);
        return component;
    }

    /// <summary>
    /// Puts a component back as it was before an upgrade that never reached its release: the chart
    /// version it runs, and Installed. The error is kept so the component still shows why.
    ///
    /// <para>Without this a refused upgrade left the component Failed and pinned to the refused
    /// version, so its Install button could only repeat the refusal, and everything that asks whether
    /// the component is installed was told it was not, while it ran on undisturbed.</para>
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    /// <param name="chartVersion">The version to restore; null when none was recorded.</param>
    public async Task RestoreAfterUnstartedUpgradeAsync(
        Guid tenantId, Guid componentId, string? chartVersion, string? error, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        component.HelmChartVersion = chartVersion;
        component.Status = ComponentStatus.Installed;
        component.LastError = error;

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Checks if a successfully installed component has companion charts defined
    /// Checks if a component has any subchart toggle fields enabled (YamlPath
    /// starting with "subchart:"). For each enabled subchart, runs a helm
    /// upgrade --install using the same repo URL and namespace as the parent.
    /// The chart name is extracted from the YamlPath (e.g. "subchart:barman-cloud").
    ///
    /// For example: cloudnative-pg with "barman-cloud-plugin" toggle enabled will
    /// install the "barman-cloud" chart from the same CNPG charts repo.
    /// </summary>
    public async Task<HelmExecutionResult> InstallSubchartsAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        // Look up the catalog entry to find subchart toggle fields.

        CatalogEntry? entry = ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);

        if (entry is null)
        {
            return new HelmExecutionResult { Success = true, Output = "" };
        }

        // Which subcharts go on, and with what values, is decided from the stored row and the catalog alone
        // (SubchartInstallCommands); each is then installed through the same door as every other helm run.
        // The credential is not read here: ExecuteHelmAsync asks the seam, which answers for the right tenant.

        StringBuilder output = new();
        bool allSuccess = true;

        foreach (HelmCommand subCommand in SubchartInstallCommands(component, entry))
        {
            HelmExecutionResult result = await ExecuteHelmAsync(tenantId, componentId, subCommand, ct);
            output.AppendLine($"--- Subchart: {subCommand.ReleaseName} ---");
            output.AppendLine(result.Output);

            if (!result.Success)
            {
                allSuccess = false;
            }
        }

        return new HelmExecutionResult
        {
            Success = allSuccess,
            Output = output.ToString()
        };
    }

    /// <summary>
    /// The helm installs a component's subcharts need: one per subchart switched on for this component,
    /// from the parent's repository into the parent's namespace, with the catalog's values for it and every
    /// value chosen for this cluster laid on top.
    ///
    /// <para>For example: istio-base installs istiod, with the registry chosen in its "Istio image registry"
    /// field as <c>global.hub</c>. Both the switch and the choice live in the component's stored values as
    /// <c># subchart:…=…</c> markers, so they belong to this cluster and survive every apply.</para>
    /// </summary>
    public static IReadOnlyList<HelmCommand> SubchartInstallCommands(ClusterComponent component, CatalogEntry entry)
    {
        List<HelmCommand> commands = [];

        foreach (ComponentFormField toggle in entry.FormFields.Where(f => f.IsSubchartToggle))
        {
            // A subchart switched off for this component is not installed.
            if (!IsSubchartEnabled(component, toggle))
            {
                continue;
            }

            // The subchart starts from the catalog's values for it. Each value chosen for this cluster is then
            // laid over them; a field left empty (or never set) means its catalog default.
            Dictionary<string, string> chosen = [];

            foreach (ComponentFormField valueField in entry.FormFields
                .Where(f => f.Subchart == toggle.Subchart && f.SubchartValuePath is not null))
            {
                string? stored = StoredMarkerValue(component, valueField);
                string? value = string.IsNullOrWhiteSpace(stored) ? valueField.DefaultValue : stored;

                if (!string.IsNullOrWhiteSpace(value))
                {
                    chosen[valueField.SubchartValuePath!] = value;
                }
            }

            string? values = !string.IsNullOrWhiteSpace(toggle.SubchartDefaultValues)
                ? toggle.SubchartDefaultValues
                : null;

            if (chosen.Count > 0)
            {
                values = YamlFormMerger.MergeFormValues(values ?? "", chosen);
            }

            // Installed from the parent's repository, into the parent's namespace.
            string repoUrl = component.HelmRepoUrl ?? entry.HelmRepoUrl ?? "";

            commands.Add(new HelmCommand
            {
                Operation = "upgrade --install",
                ReleaseName = toggle.Subchart!,
                ChartReference = $"{repoUrl}/{toggle.Subchart}",
                Namespace = component.Namespace ?? entry.DefaultNamespace ?? "default",
                RepoUrl = repoUrl,
                HasValues = values is not null,
                ValuesYaml = values
            });
        }

        return commands;
    }

    /// <summary>
    /// Determines if a subchart toggle is enabled for a component by checking
    /// whether the component's HelmValues contains a marker comment for the field.
    /// Since subchart toggles don't map to YAML paths, we check the default value
    /// from the catalog — unless the component has an explicit override stored.
    /// </summary>
    private static bool IsSubchartEnabled(ClusterComponent component, ComponentFormField field)
    {
        // Subchart toggles store their value as a comment marker in HelmValues:
        // "# subchart:barman-cloud=true" or "# subchart:barman-cloud=false"
        // If no marker exists, fall back to the catalog default.

        string value = StoredMarkerValue(component, field) ?? field.DefaultValue ?? "";

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What a "subchart:" field holds for this component: the text after <c># {YamlPath}=</c> on its marker
    /// line in the stored values, or null when the component has no marker for it.
    /// </summary>
    private static string? StoredMarkerValue(ClusterComponent component, ComponentFormField field)
    {
        string marker = $"# {field.YamlPath}=";

        if (string.IsNullOrWhiteSpace(component.HelmValues))
        {
            return null;
        }

        foreach (string line in component.HelmValues.Split('\n'))
        {
            if (line.TrimStart().StartsWith(marker, StringComparison.Ordinal))
            {
                return line.TrimStart()[marker.Length..].Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Uninstalls any subcharts (e.g. Barman Cloud Plugin) that were installed
    /// alongside the parent component. The subchart list is derived from the
    /// catalog entry's toggle fields; only enabled subcharts are removed.
    /// Returns the combined Helm output for all subchart uninstalls.
    /// </summary>
    public async Task<HelmExecutionResult> UninstallSubchartsAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        CatalogEntry? entry = ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);

        if (entry is null)
        {
            return new HelmExecutionResult { Success = true, Output = "" };
        }

        StringBuilder output = new();
        bool allSuccess = true;

        foreach (ComponentFormField field in entry.FormFields)
        {
            // Only a subchart's switch names a release of its own; a value set in a subchart's values
            // ("subchart:istiod:global:hub") has nothing to remove.
            if (!field.IsSubchartToggle)
            {
                continue;
            }

            string subchartName = field.Subchart!;

            if (!IsSubchartEnabled(component, field))
            {
                continue;
            }

            string ns = component.Namespace ?? entry.DefaultNamespace ?? "default";
            // The credential was read here only to check it existed; ExecuteHelmAsync below asks
            // the seam, which answers the same question — and answers it for the right tenant.

            HelmCommand subCommand = new()
            {
                Operation = "uninstall",
                ReleaseName = subchartName,
                Namespace = ns
            };

            HelmExecutionResult result = await ExecuteHelmAsync(tenantId, componentId, subCommand, ct);

            // "release: not found" means the subchart was never installed (e.g. the install
            // failed before Helm recorded the release). Treat this as already-uninstalled
            // so a missing subchart never blocks the parent component from being removed.
            if (!result.Success && result.Output.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                result = new HelmExecutionResult { Success = true, Output = result.Output };
            }

            output.AppendLine($"--- Subchart: {subchartName} ---");
            output.AppendLine(result.Output);

            if (!result.Success)
            {
                allSuccess = false;
            }
        }

        return new HelmExecutionResult
        {
            Success = allSuccess,
            Output = output.ToString()
        };
    }

    /// <summary>
    /// Validates that a component can be uninstalled and transitions it to
    /// Uninstalling status. Only installed or failed components can be uninstalled.
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task<ClusterComponent> PrepareUninstallAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        if (component.Status is ComponentStatus.NotInstalled)
        {
            throw new InvalidOperationException(
                "Component is not installed. Nothing to uninstall.");
        }

        if (component.Status is ComponentStatus.Installing or ComponentStatus.Uninstalling)
        {
            throw new InvalidOperationException(
                "Component has an operation in progress. Wait for it to complete.");
        }

        component.Status = ComponentStatus.Uninstalling;
        component.LastError = null;
        await db.SaveChangesAsync(ct);
        return component;
    }

    /// <summary>
    /// Records the result of a Helm uninstall operation. On success, resets
    /// the component to NotInstalled so it can be reinstalled later if needed.
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task<ClusterComponent> MarkUninstallResultAsync(
        Guid tenantId, Guid componentId, bool success, string? error = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        if (success)
        {
            component.Status = ComponentStatus.NotInstalled;
            component.InstalledAt = null;
            component.LastError = null;
        }
        else
        {
            component.Status = ComponentStatus.Failed;
            component.LastError = error;
        }

        await db.SaveChangesAsync(ct);
        return component;
    }

    /// <summary>
    /// Clears the LastError on a component without changing its status.
    /// Used when a user dismisses an error notification — the component
    /// stays in its current state, we just stop showing the old error.
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task ClearErrorAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        component.LastError = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Builds a HelmCommand for installing or upgrading a component.
    /// Uses "upgrade --install" which is idempotent — installs if not present,
    /// upgrades if already installed. For Manifest-type components, produces
    /// a "kubectl-apply" operation instead (applies raw YAML to the cluster).
    /// </summary>
    public async Task<HelmCommand> GetInstallCommandAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        // Manifest components are applied via kubectl, not helm.
        // Their HelmValues field contains raw Kubernetes YAML manifests.
        // Substitute any %%PLACEHOLDER%% tokens from vault-backed FormFields before applying.

        if (component.ComponentType == "Manifest")
        {
            CatalogEntry? manifestCatalog =
                ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);

            // A workload EntKube publishes itself is applied from the catalog, not from the copy
            // stored when it was registered: its manifest carries the image version, so the stored
            // copy would put the old version back on every apply. See ManifestFollowsCatalog.
            string storedOrCatalog = manifestCatalog is { ManifestFollowsCatalog: true, DefaultValues: not null }
                ? manifestCatalog.DefaultValues
                : component.HelmValues ?? "";

            string manifestYaml = await SubstituteManifestPlaceholdersAsync(storedOrCatalog, component, ct);

            // Its image comes from EntKube's private registry, and it is the cluster's kubelet that
            // pulls it. The credential has to be in the namespace before the pod is — otherwise the
            // component is reported as installed and sits in ImagePullBackOff.
            if (manifestCatalog?.ImageRegistryHost is not null)
            {
                await EnsureImagePullSecretAsync(tenantId, component, manifestCatalog, ct);
            }

            // Refuse a manifest with nothing in it, here, rather than letting kubectl say
            // "error: no objects passed to apply" — which is true, unhelpful, and names neither the
            // component nor the reason.
            //
            // The state it catches is real and specific: several catalog entries (the mail stack) ship a
            // COMMENT as their default values, because their manifest is rendered from configuration
            // rather than merged from form fields. Register one down a path that forgets to render it and
            // this is exactly what is stored — a document that parses fine and declares no objects.
            if (!ContainsKubernetesObjects(manifestYaml))
            {
                throw new InvalidOperationException(
                    $"'{component.Name}' has no manifest to apply — its stored configuration contains no "
                    + "Kubernetes objects. For components whose manifest is generated from their settings "
                    + "(the mail stack), open the component's settings and save them once; that is what "
                    + "renders the manifest.");
            }

            // Do not pass Namespace — every resource in a Manifest already declares its own
            // namespace in metadata. Passing --namespace would cause kubectl to reject any
            // resource whose metadata.namespace differs from the component's default namespace.
            return new HelmCommand
            {
                Operation = "kubectl-apply",
                ReleaseName = component.ReleaseName ?? component.Name,
                HasValues = !string.IsNullOrWhiteSpace(manifestYaml),
                ValuesYaml = manifestYaml
            };
        }

        // ManifestUrl components use kubectl apply -f <url> directly.
        // HelmRepoUrl holds the manifest URL; no local YAML needed.

        if (component.ComponentType == "ManifestUrl")
        {
            // Follow the catalog's URL, not the one captured when this component was registered.
            // For a ManifestUrl component the URL *is* the version — these are release assets
            // pinned to a tag — so a stored URL means the component re-applies the version it was
            // installed at, for ever, and "upgrade the CRDs" becomes a button that reinstalls the
            // old ones and reports success. There is no version field to bump instead: for Helm
            // components that job belongs to HelmChartVersion, and this path has no equivalent.
            CatalogEntry? urlCatalog =
                ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);

            string? catalogUrl = urlCatalog?.ComponentType == "ManifestUrl"
                ? urlCatalog.HelmRepoUrl
                : null;

            if (!string.IsNullOrWhiteSpace(catalogUrl) && catalogUrl != component.HelmRepoUrl)
            {
                logger.LogInformation(
                    "Component {Component} applies the catalog manifest {CatalogUrl} rather than its " +
                    "registered {StoredUrl}", component.Name, catalogUrl, component.HelmRepoUrl);
            }

            return new HelmCommand
            {
                Operation = "kubectl-apply-url",
                ReleaseName = component.ReleaseName ?? component.Name,
                ManifestUrl = catalogUrl ?? component.HelmRepoUrl,
                // From the catalog, like the URL: the patches are written against the URL it pins.
                ManifestPatches = catalogUrl is not null ? urlCatalog!.ManifestPatches : []
            };
        }

        // Resolve any vault secrets and inject them into the values YAML.
        // Secret form fields (like Grafana admin password) are stored encrypted
        // in the vault rather than in plain text in HelmValues. At install time,
        // we decrypt them and merge into the YAML so Helm gets the full picture.

        string? valuesYaml = await InjectSecretsIntoValuesAsync(component, ct);

        // EntKube Telemetry Collector: the ingest URL and per-cluster token are control-plane values the
        // cluster cannot derive, and the catalog ships them as REPLACE_WITH_* placeholders. A collector
        // installed with those still starts, reports Ready and passes its health check while every export
        // fails against a host that does not resolve — the Logs tab then stays empty with nothing looking
        // broken. New registrations get them pre-filled; heal anything older here so one Apply fixes it.
        CatalogEntry? valuesCatalog = ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);

        if (TelemetryIngestDefaults.IsCollector(valuesCatalog))
        {
            (string? healed, string? mintedToken) = TelemetryIngestDefaults.FillPlaceholders(
                valuesYaml, component.ClusterId, component.Cluster.TenantId, ingestTokens, configuration);
            valuesYaml = healed;

            // The vault can hold the placeholder itself: InjectSecretsIntoValuesAsync recovers a missing
            // secret from the stored values, so a placeholder install writes "REPLACE_WITH_INGEST_TOKEN"
            // back as the token. Overwrite it, or the next install would re-inject the placeholder.
            if (mintedToken is not null)
            {
                await vaultService.SetComponentSecretAsync(
                    component.Cluster.TenantId, component.Id,
                    TelemetryIngestDefaults.TokenSecretName(valuesCatalog!), mintedToken, ct);
            }

            // The migration path for every collector installed while clusters held their own telemetry:
            // anything still addressed at an in-cluster indexer is moved back to the management plane on
            // the next apply. New installs never take this route — the endpoint is the management plane's
            // from registration onwards — so this only ever heals an existing one, and an endpoint the
            // operator chose is left alone.
            (string? repointed, bool didRepoint) =
                TelemetryIngestDefaults.RepointToManagementPlane(valuesYaml, configuration);
            valuesYaml = repointed;

            if (didRepoint)
            {
                // Recorded on the component, not merely rendered into this one invocation. This is now
                // where the collector actually ships, so the Components tab should say so — and the read
                // path decides whether the management plane or the cluster's node holds the data by
                // reading exactly this value, so a repoint it cannot see would send every log and trace
                // view to whichever store is empty.
                //
                // Applied to the STORED values, never to valuesYaml above: that document has had the
                // vault's secrets merged into it and must not be written back in the clear.
                (string? storedRepoint, bool storedChanged) =
                    TelemetryIngestDefaults.RepointToManagementPlane(component.HelmValues, configuration);

                if (storedChanged)
                {
                    component.HelmValues = storedRepoint;
                    await db.SaveChangesAsync(ct);
                }

                logger.LogInformation(
                    "Repointed collector {Component} on cluster {ClusterId} at the management plane "
                    + "({Url}); its logs and traces are held by EntKube again.",
                    component.Name, component.ClusterId,
                    TelemetryIngestDefaults.IngestUrl(configuration));
            }
        }

        // In-cluster telemetry nodes: the tenant/cluster identity and both bearer tokens are control-plane
        // values the cluster cannot derive. New registrations get them written up front; heal anything
        // registered before that existed here, so one Apply fixes it rather than a delete and re-add.
        // The chart refuses to render without an identity, so this is a loud failure — but still one an
        // operator should not have to resolve by hand.
        if (EntKubeTelemetryService.IsTelemetryNode(valuesCatalog))
        {
            valuesYaml = await entKubeTelemetry.FillMissingIdentityAsync(component, valuesYaml, ct);

            // A querier holds no data of its own: it federates the hot tier and the segment list from the
            // indexer's Service. That Service name contains the indexer's RELEASE name, so a querier
            // registered from a catalog literal can be pointed at a host that resolves nowhere — and then
            // every query fails on both tiers with a DNS error while both pods look perfectly healthy.
            // Corrected here so re-applying the component fixes it.
            (string? repointedQuerier, string? indexerUrl) =
                await entKubeTelemetry.FixQuerierIndexerUrlAsync(tenantId, component, valuesYaml, ct);
            valuesYaml = repointedQuerier;

            if (indexerUrl is not null)
            {
                logger.LogInformation(
                    "Repointed telemetry querier {Component} on cluster {ClusterId} at {Url} — its previous "
                    + "indexer address did not resolve to a Service in this cluster.",
                    component.Name, component.ClusterId, indexerUrl);
            }
        }

        // Components whose image EntKube publishes to a private registry need the CLUSTER to hold a
        // credential — EntKube's own does not reach the kubelet. Created from configuration here, so the
        // install works without an operator hand-building a Secret per cluster. An imagePullSecrets value
        // they set themselves wins: naming an existing Secret is a legitimate choice.
        if (valuesCatalog?.ImageRegistryHost is not null
            && !NamesOperatorChosenPullSecret(valuesYaml))
        {
            string? pullSecret = await EnsureImagePullSecretAsync(
                tenantId, component, valuesCatalog, ct);

            if (pullSecret is not null)
            {
                valuesYaml = YamlFormMerger.MergeFormValues(valuesYaml ?? "",
                    new Dictionary<string, string> { [PullSecretPath] = pullSecret });
            }
        }

        // Istio gateways: when a wg-easy component is present on the cluster, expose the
        // WireGuard UDP port on the gateway's LoadBalancer so VPN traffic rides the
        // gateway IP. Injected here (like secret injection) so both Apply and
        // Save & Apply pick it up without re-editing the gateway's stored values.
        //
        // The external gateway ("istio") is wg-easy's default target, so it gets the
        // port whenever any wg-easy exists — robust even if the WG_GATEWAY_NAME secret
        // wasn't captured. The internal gateway only gets it when a wg-easy explicitly
        // targets it (its WG_GATEWAY_NAME == this gateway's release name).
        if (component.Name is "istio" or "istio-internal")
        {
            string gatewayRelease = (component.ReleaseName ?? component.Name).Trim();

            // Only installed wg-easy components count — so re-applying the gateway after
            // a wg-easy uninstall (status → NotInstalled) drops the port again.
            List<ClusterComponent> wgComponents = await db.ClusterComponents
                .Include(c => c.Cluster)
                .Where(c => c.ClusterId == component.ClusterId
                    && c.Name == "wg-easy"
                    && c.Status == ComponentStatus.Installed)
                .ToListAsync(ct);

            bool inject = false;

            if (wgComponents.Count > 0)
            {
                // External gateway is the default target → always expose the port.
                if (component.Name == "istio")
                {
                    inject = true;
                }
                else
                {
                    // Internal gateway → only if a wg-easy explicitly targets it.
                    foreach (ClusterComponent wg in wgComponents)
                    {
                        string? target = await vaultService.GetComponentSecretValueAsync(
                            wg.Cluster.TenantId, wg.Id, "WG_GATEWAY_NAME", ct);

                        if (string.Equals(target?.Trim(), gatewayRelease, StringComparison.OrdinalIgnoreCase))
                        {
                            inject = true;
                            break;
                        }
                    }
                }
            }

            if (inject)
            {
                valuesYaml = YamlFormMerger.EnsureWireGuardGatewayPort(valuesYaml ?? "");
            }
        }

        // Keycloak: the chart's own ServiceMonitor, where the catalog put it there, is turned off in two cases
        // only, both read from the cluster (see KeycloakChartMonitorGoesAsync). Elsewhere the stored block is
        // handed to helm as it is.
        //
        // ⚠️ BEFORE the theme fragments below. They are joined on as text, so a component with extraVolumes
        // of its own gets that key twice: helm takes the last, and the YAML parser refuses the document —
        // after them, this step would read such a Keycloak as empty and leave its monitor on.
        if (component.HelmChartName == "keycloakx"
            && valuesYaml is not null
            && YamlFormMerger.CarriesCatalogKeycloakMonitor(valuesYaml)
            && await KeycloakChartMonitorGoesAsync(tenantId, component, ct))
        {
            valuesYaml = YamlFormMerger.TurnOffCatalogKeycloakMonitor(valuesYaml);
        }

        // Keycloak: render any named-theme volumes / copier init container / login mount into
        // the chart's extra* values so Helm manages them alongside the StatefulSet. Without
        // this, `helm upgrade` resets the chart-managed volumes (dropping the out-of-band theme
        // volumes) while the theme init container survives — leaving volumeMounts that point at
        // missing volumes and failing the upgrade.
        if (component.HelmChartName == "keycloakx")
        {
            string themeExtras = await keycloakService.BuildKeycloakThemeHelmExtrasAsync(tenantId, component.Id, ct);
            valuesYaml = MergeYamlBlocks(valuesYaml, themeExtras);
        }

        // Fill in top-level keys the catalog has grown since this component was registered.
        // Catalog DefaultValues are read once, at registration; from then on the component carries
        // its own copy, so a fix shipped in the catalog reaches new installs and nothing else.
        // (Subcharts do not have this problem — they re-read SubchartDefaultValues every apply,
        // which is why an istiod change lands while the same edit to a gateway does not.)
        //
        // One key must not arrive that way. The catalog's Mimir now says `minio.enabled: false`,
        // and for a Mimir whose values never mentioned MinIO the fill-in would add that line and
        // Helm would delete MinIO's volume on this very apply. So the chart's own default is
        // written down first, where it was only implied.
        if (component.HelmChartName == "mimir-distributed")
        {
            valuesYaml = MimirService.PinChartMinio(valuesYaml);
        }

        valuesYaml = FillMissingCatalogDefaults(valuesYaml, valuesCatalog?.DefaultValues);

        // trust-manager: `secretTargets.enabled: true` without the permission that goes with it produces a
        // controller that watches Secrets it cannot list — a crash loop with nothing in any Bundle status to
        // explain it. The fill-in above cannot repair that, because a component that already carries a
        // `secretTargets` block has the key "present but different" and is left alone by design. Running
        // after it means both a stored block and a just-filled one are corrected, and neither an absent
        // block nor a disabled one is touched.
        if (component.HelmChartName == "trust-manager")
        {
            valuesYaml = YamlFormMerger.EnsureTrustManagerSecretTargets(valuesYaml ?? "");
        }

        // OBI: same shape, same reason. Its memory bounds all live under config.data, so a component
        // registered before they existed has the key "present" and the fill-in above leaves every one of
        // them behind — the agent keeps loading thirteen protocol probe sets per executable, full-size
        // eBPF maps, and a RED-metrics endpoint nothing scrapes. Only genuinely absent keys are filled.
        if (component.HelmChartName == "opentelemetry-ebpf-instrumentation")
        {
            // RED metrics follow the cluster: on where kube-prometheus-stack is installed, forced off
            // where it is not — a ServiceMonitor on a cluster without the Prometheus Operator's CRDs
            // fails the whole release. Asked of Catalog's one answer, the query the metrics views use,
            // and asked at every apply, so installing Prometheus and re-applying this turns them on.
            //
            // ⚠️ BEFORE the bounds below, which write `prometheus_export.port: 0` when the block is
            // absent. This step reads 0 as the operator's "off" (it cannot tell whose 0 it is), so
            // running second would turn an old install's absent port — which this step makes 9090 —
            // into a 0 it then respects.
            EntKube.Contracts.Catalog.InstalledComponent? prometheus =
                await EntKube.Web.Modules.Api.CatalogApi.FindPrometheusAsync(
                    db.ClusterComponents, tenantId, component.ClusterId, ct);

            valuesYaml = prometheus is not null
                ? YamlFormMerger.EnableObiPrometheusMetrics(valuesYaml ?? "", PrometheusReleaseName(prometheus))
                : YamlFormMerger.KeepObiPrometheusMetricsOff(valuesYaml ?? "");

            valuesYaml = YamlFormMerger.EnsureObiResourceBounds(valuesYaml ?? "");
        }

        // kube-prometheus-stack: the monitor-selector flags and the annotation scrape job live under
        // prometheus.prometheusSpec, and every install has a `prometheus` key — so, like OBI's bounds, they
        // reached new installs only. Older ones kept selecting nothing other operators create.
        if (component.HelmChartName == "kube-prometheus-stack")
        {
            valuesYaml = YamlFormMerger.EnsurePrometheusScrapeDefaults(valuesYaml ?? "", valuesCatalog?.DefaultValues);

            // EntKube's own alert rules follow the catalog on every apply, so a rule corrected
            // after an incident reaches the clusters that already exist. See PlatformAlertRules.
            valuesYaml = YamlFormMerger.EnsurePlatformAlertRules(valuesYaml ?? "", valuesCatalog?.DefaultValues);
        }

        // SeaweedFS: its NetworkPolicies close the metrics port to everyone but its own pods, so the cluster's
        // Prometheus is let in by name. Asked of Catalog's one answer at every apply, like OBI above.
        //
        // ⚠️ AFTER FillMissingCatalogDefaults: an install with no networkPolicy key gets the catalog's, enabled,
        // from that step. Run before it, this would find no policy to add to, and the port would then be closed.
        if (component.HelmChartName == "seaweedfs" && valuesYaml is not null)
        {
            EntKube.Contracts.Catalog.InstalledComponent? prometheus =
                await EntKube.Web.Modules.Api.CatalogApi.FindPrometheusAsync(
                    db.ClusterComponents, tenantId, component.ClusterId, ct);

            valuesYaml = YamlFormMerger.LetPrometheusReachSeaweedFs(
                valuesYaml, EntKube.Web.Services.ScrapeMonitors.PrometheusScrapeAllowance.NamespaceToAdmit(prometheus));
        }

        string releaseName = component.ReleaseName ?? component.Name;
        string chartRef = !string.IsNullOrWhiteSpace(component.HelmRepoUrl)
            ? $"{component.HelmRepoUrl}/{component.HelmChartName}"
            : component.HelmChartName ?? component.Name;

        // Catalog-registered components keep their key as the component Name, so the entry resolved
        // above also carries an extended install timeout for heavy/DaemonSet charts.
        string installTimeout = valuesCatalog?.InstallTimeout ?? "10m0s";

        return new HelmCommand
        {
            Operation = "upgrade --install",
            ReleaseName = releaseName,
            ChartReference = chartRef,
            Namespace = component.Namespace,
            RepoUrl = component.HelmRepoUrl,
            Version = component.HelmChartVersion,
            HasValues = !string.IsNullOrWhiteSpace(valuesYaml),
            ValuesYaml = valuesYaml,
            Timeout = installTimeout,
            NamespacePodSecurity = valuesCatalog?.PodSecurity
        };
    }

    /// <summary>
    /// Whether the catalog's Keycloak ServiceMonitor block is turned off for this apply. Asked only of a Keycloak
    /// that carries that block, and read from the cluster:
    ///
    /// <list type="number">
    /// <item><b>The cluster does not serve the ServiceMonitor kind</b> (no monitoring.coreos.com CRD). The chart
    /// renders the object without asking, and helm refuses the whole release ("no matches for kind
    /// ServiceMonitor"), so Keycloak would not install at all. Off, whatever else is true.</item>
    /// <item><b>The monitor engine's own ServiceMonitor for this Keycloak already stands</b>
    /// (its name for this release, in this namespace, on this Keycloak's own cluster, ours by
    /// <see cref="EntKube.Web.Services.ScrapeMonitors.ScrapeMonitorIdentity.Stands"/>, the planner's own rule). The
    /// chart's beside it would double every number. Off.</item>
    /// </list>
    ///
    /// <para><b>Everywhere else it stays as stored.</b> Where EntKube's Prometheus selects the chart's monitor,
    /// the planner sees Keycloak covered and never makes ours, so the chart's goes on scraping. Where it does not
    /// select it, the planner makes ours and the next apply turns the chart's off; until then an unselected
    /// monitor beside ours doubles nothing. Where the planner makes nothing (no catalog Prometheus, a sharded
    /// or ambiguous one, a Prometheus EntKube did not install), a working monitor is never removed.</para>
    ///
    /// <para><b>Unknown fails the apply.</b> A cluster that cannot be reached, a CRD probe or a monitor read that
    /// fails: this throws <see cref="MonitorHandoverUnknownException"/> before helm is given anything, rather than
    /// guess which of a refused release, a double scrape or a lost one to risk. The install flow ends the
    /// component Failed on it, as it does a helm that failed.</para>
    /// </summary>
    private async Task<bool> KeycloakChartMonitorGoesAsync(
        Guid tenantId, ClusterComponent component, CancellationToken ct)
    {
        try
        {
            EntKube.Web.Services.Clusters.IClusterClient cluster =
                await clusterClients.ForAsync(tenantId, component.ClusterId, ct)
                ?? throw new MonitorHandoverUnknownException(MonitorHandoverUnknownException.Say(
                    component.Name, "the cluster has no stored kubeconfig, or is not this tenant's."));

            if (!await EngineMonitorOnCluster.KindIsServedAsync(
                    cluster, EntKube.Web.Services.ScrapeMonitors.MonitorKind.ServiceMonitor, ct))
            {
                return true;
            }

            EntKube.Web.Services.ScrapeMonitors.MonitorSpec? ours = EngineMonitorOnCluster.ForComponent(
                new EntKube.Contracts.Catalog.InstalledComponent(
                    component.Id, tenantId, component.ClusterId, "", Guid.Empty, component.Name,
                    component.ComponentType, EntKube.Contracts.Catalog.ComponentStatus.Installed,
                    component.Namespace, component.ReleaseName, component.HelmChartName, component.HelmChartVersion,
                    component.HelmValues, component.Configuration, null, component.InstalledAt));

            return ours is not null && EntKube.Web.Services.ScrapeMonitors.ScrapeMonitorIdentity.Stands(
                await EngineMonitorOnCluster.ListAsync(cluster, ours.Identity.Kind, ours.Identity.Namespace, ct),
                ours, cluster.ClusterId);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MonitorHandoverUnknownException))
        {
            throw new MonitorHandoverUnknownException(MonitorHandoverUnknownException.Say(component.Name, ex.Message), ex);
        }
    }

    /// <summary>
    /// The helm release the cluster's kube-prometheus-stack actually runs under — the value its
    /// <c>release: &lt;name&gt;</c> monitor selector matches when the NilUsesHelmValues flags are still true.
    ///
    /// <para><c>ReleaseName ?? Name</c>, the same expression this class installs it with (see
    /// <see cref="GetInstallCommandAsync"/>): a component with no stored ReleaseName was installed under its
    /// Name, so the catalog's default release would be the wrong label for any Prometheus whose Name
    /// is not the default. The catalog's default is only the last resort for a blank Name.</para>
    /// </summary>
    private static string PrometheusReleaseName(EntKube.Contracts.Catalog.InstalledComponent prometheus)
    {
        string? release = string.IsNullOrWhiteSpace(prometheus.ReleaseName) ? prometheus.Name : prometheus.ReleaseName;
        return !string.IsNullOrWhiteSpace(release)
            ? release.Trim()
            : ComponentCatalog.GetByKey(EntKube.Contracts.Catalog.PrometheusPresence.HelmChartName)?.DefaultReleaseName
              ?? EntKube.Contracts.Catalog.PrometheusPresence.HelmChartName;
    }

    /// <summary>
    /// Adds top-level keys from the catalog's current defaults that the component's stored values
    /// do not mention at all. A key the operator has set — to anything, including a value that
    /// differs from the catalog — is left exactly as it is.
    ///
    /// This is deliberately top-level and deliberately additive. Merging deeply would let a
    /// catalog edit reach inside a structure the operator owns: the gateway's stored
    /// <c>service.ports</c> list is shorter than the catalog's, and growing it behind their back
    /// would open a port on an internet-facing LoadBalancer that nobody asked for. Absent-means-
    /// unconsidered is a defensible inference; present-but-different is a decision.
    ///
    /// Empty stored values are left empty rather than filled from the catalog wholesale. A
    /// component installed with no values at all is one where every catalog key is "missing", and
    /// pouring the entire default document into it on the next upgrade is not a fill-in, it is a
    /// reinstall with different settings.
    ///
    /// Works on text rather than a parsed document because these values carry EntKube's own
    /// <c>#{" "}subchart:name=true</c> markers in YAML comments, and a parse/serialise round trip
    /// would drop them — silently disabling the subchart on the next apply.
    /// </summary>
    public static string? FillMissingCatalogDefaults(string? storedValues, string? catalogDefaults)
    {
        if (string.IsNullOrWhiteSpace(storedValues) || string.IsNullOrWhiteSpace(catalogDefaults))
        {
            return storedValues;
        }

        HashSet<string> present = new(TopLevelKeys(storedValues), StringComparer.Ordinal);
        List<string> additions = [];

        foreach ((string key, string block) in TopLevelBlocks(catalogDefaults))
        {
            if (!present.Contains(key))
            {
                additions.Add(block.TrimEnd());
            }
        }

        return additions.Count == 0
            ? storedValues
            : MergeYamlBlocks(storedValues, string.Join("\n", additions) + "\n");
    }

    /// <summary>Top-level mapping keys in a values document (column-zero <c>key:</c> lines).</summary>
    private static IEnumerable<string> TopLevelKeys(string yaml) =>
        TopLevelBlocks(yaml).Select(b => b.Key);

    /// <summary>
    /// Splits a values document into its top-level keys and the text belonging to each — the
    /// key's own line, everything indented under it, and any comment lines immediately above it,
    /// which are almost always that key's explanation and are worth carrying across with it.
    /// </summary>
    private static List<(string Key, string Block)> TopLevelBlocks(string yaml)
    {
        string[] lines = yaml.Replace("\r\n", "\n").Split('\n');
        List<(string Key, string Block)> blocks = [];

        // Comment/blank lines seen since the last key, held back until we know whether a
        // top-level key follows them (in which case they belong to it).
        List<string> pending = [];
        string? currentKey = null;
        List<string> current = [];

        void Flush()
        {
            if (currentKey is not null) blocks.Add((currentKey, string.Join("\n", current)));
            currentKey = null;
            current = [];
        }

        foreach (string line in lines)
        {
            string trimmed = line.TrimStart();

            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                // Inside a block, keep the comment with it; between blocks, hold it for the next.
                if (currentKey is not null) current.Add(line);
                else pending.Add(line);
                continue;
            }

            bool isTopLevel = line.Length > 0 && !char.IsWhiteSpace(line[0]) && !trimmed.StartsWith('-');
            int colon = isTopLevel ? line.IndexOf(':') : -1;

            if (colon > 0)
            {
                Flush();
                currentKey = line[..colon].Trim();
                current = [.. pending, line];
                pending = [];
                continue;
            }

            if (currentKey is not null)
            {
                current.AddRange(pending);
                pending = [];
                current.Add(line);
            }
        }

        Flush();
        return blocks;
    }

    /// <summary>
    /// Appends a YAML block of additional top-level keys to a values document, ensuring a
    /// newline separates them. Returns the base unchanged when there is nothing to add.
    /// </summary>
    private static string? MergeYamlBlocks(string? baseYaml, string extra)
    {
        if (string.IsNullOrEmpty(extra))
            return baseYaml;

        if (string.IsNullOrEmpty(baseYaml))
            return extra;

        return baseYaml.EndsWith('\n') ? baseYaml + extra : baseYaml + "\n" + extra;
    }

    /// <summary>
    /// Builds a HelmCommand for uninstalling a component.
    /// For Manifest-type components, produces a "kubectl-delete" operation.
    /// </summary>
    /// <param name="tenantId">
    /// Whose component. Its sibling <see cref="GetInstallCommandAsync"/> has always taken one.
    /// </param>
    public async Task<HelmCommand> GetUninstallCommandAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent component = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        string releaseName = component.ReleaseName ?? component.Name;

        // Manifest components are deleted via kubectl, not helm uninstall.

        if (component.ComponentType == "Manifest")
        {
            // Substitute %%PLACEHOLDER%% tokens before deleting — same as install.
            // Without this, kubectl gets raw placeholders (e.g. %%WG_GATEWAY%%) which
            // are invalid YAML and fail to parse, leaving resources orphaned.
            string manifestYaml = await SubstituteManifestPlaceholdersAsync(
                component.HelmValues ?? "", component, ct);

            // No Namespace — same reason as install: resources declare their own namespaces.
            return new HelmCommand
            {
                Operation = "kubectl-delete",
                ReleaseName = releaseName,
                HasValues = !string.IsNullOrWhiteSpace(manifestYaml),
                ValuesYaml = manifestYaml
            };
        }

        // ManifestUrl CRD bundles are cluster-scoped infra — skip uninstall to avoid breaking dependents.
        // A component the cluster provides was never EntKube's to remove: its ReleaseName, when set,
        // names somebody else's Helm release.

        if (component.ComponentType is "ManifestUrl" or ClusterProvidedComponents.ComponentType)
        {
            return new HelmCommand
            {
                Operation = "noop",
                ReleaseName = releaseName
            };
        }

        return new HelmCommand
        {
            Operation = "uninstall",
            ReleaseName = releaseName,
            Namespace = component.Namespace
        };
    }

    /// <summary>
    /// Resolves vault secrets for a component and merges them into the Helm values YAML.
    /// Looks up the component's catalog entry to find which form fields are secret-backed,
    /// then decrypts the corresponding vault secrets and injects them at the correct YAML paths.
    /// Returns the merged YAML (or the original if no secrets exist).
    /// </summary>
    /// <summary>
    /// Queries a Service's external LoadBalancer IP (or hostname for providers that
    /// use DNS names instead of IPs, such as AKS with Azure DNS integration).
    /// Returns null if the LB is not yet assigned or the cluster is unreachable.
    /// </summary>
    public async Task<string?> GetServiceExternalIpAsync(
        Guid tenantId, Guid clusterId, string serviceName, string ns, CancellationToken ct = default)
    {
        EntKube.Web.Services.Clusters.IClusterClient? cluster =
            await clusterClients.ForAsync(tenantId, clusterId, ct);

        if (cluster is null) return null;

        try
        {
            // One list and two reads of it, rather than two `kubectl get -o jsonpath` runs with
            // the credential written beside them. IP first — most cloud providers and MetalLB set
            // .ingress[0].ip — then hostname, which AWS ELB and some AKS configs use instead.
            string json = await cluster.GetJsonAsync("services", ns, ct: ct);

            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out JsonElement items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement svc in items.EnumerateArray())
            {
                if (!svc.TryGetProperty("metadata", out JsonElement md)
                    || !md.TryGetProperty("name", out JsonElement nameEl)
                    || nameEl.GetString() != serviceName)
                {
                    continue;
                }

                // Indexed only after checking the array is non-empty: `[0]` on a present-but-empty
                // array throws, and a Service with no ingress yet is the normal case while a load
                // balancer is still being provisioned.
                if (!svc.TryGetProperty("status", out JsonElement status)
                    || !status.TryGetProperty("loadBalancer", out JsonElement lb)
                    || !lb.TryGetProperty("ingress", out JsonElement ingress)
                    || ingress.ValueKind != JsonValueKind.Array
                    || ingress.GetArrayLength() == 0)
                {
                    return null;
                }

                JsonElement first = ingress[0];

                if (first.TryGetProperty("ip", out JsonElement ipEl)
                    && ipEl.GetString() is { Length: > 0 } ip)
                {
                    return ip;
                }

                return first.TryGetProperty("hostname", out JsonElement hostEl)
                    && hostEl.GetString() is { Length: > 0 } hostname
                        ? hostname : null;
            }

            return null;
        }
        catch (Exception ex)
        {
            // The caller treats null as "not ready yet", which is what a failed read means here.
            logger.LogDebug(ex, "Could not read the external address of {Service} in {Namespace}", serviceName, ns);
            return null;
        }
    }

    /// <summary>
    /// Replaces %%PLACEHOLDER%% tokens in a Manifest-type component's YAML with
    /// values retrieved from the vault. This allows FormFields like GatewaySelector
    /// to inject values that must appear verbatim in the YAML (e.g. a gateway name
    /// in an EnvoyFilter workloadSelector) rather than at a YAML dot-notation path.
    /// Only fields with both StoreAsSecret=true and ManifestPlaceholder set are processed.
    /// </summary>
    /// <summary>
    /// Resolves the Istio gateway a wg-easy component targets: the one named in its
    /// WG_GATEWAY_NAME secret, falling back to the external "istio" gateway. Only
    /// installed gateways are considered. Returns null if none match. Does not require
    /// wg-easy itself to be installed, so it can be called before an uninstall to
    /// capture the gateway that must later be re-applied to strip the UDP port.
    /// </summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task<Guid?> ResolveWireGuardGatewayIdAsync(
        Guid tenantId, Guid wgComponentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        ClusterComponent? wg = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == wgComponentId && c.Cluster.TenantId == tenantId, ct);

        if (wg is null || wg.Name != "wg-easy")
            return null;

        string? target = (await vaultService.GetComponentSecretValueAsync(
            wg.Cluster.TenantId, wg.Id, "WG_GATEWAY_NAME", ct))?.Trim();

        List<ClusterComponent> gateways = await db.ClusterComponents
            .Where(c => c.ClusterId == wg.ClusterId
                && (c.Name == "istio" || c.Name == "istio-internal")
                && c.Status == ComponentStatus.Installed)
            .ToListAsync(ct);

        // Prefer the gateway wg-easy explicitly targets; otherwise the external one.
        ClusterComponent? gateway = gateways.FirstOrDefault(g =>
                string.Equals((g.ReleaseName ?? g.Name).Trim(), target, StringComparison.OrdinalIgnoreCase))
            ?? gateways.FirstOrDefault(g => g.Name == "istio");

        return gateway?.Id;
    }

    /// <summary>
    /// Re-applies a gateway via helm upgrade. The WireGuard UDP port is added or dropped
    /// automatically by GetInstallCommandAsync based on whether an installed wg-easy still
    /// targets it — so this both adds the port (after wg-easy install) and removes it
    /// (after wg-easy uninstall).
    /// </summary>
    public async Task<HelmExecutionResult?> ReapplyGatewayAsync(
        Guid tenantId, Guid gatewayId, CancellationToken ct = default)
    {
        HelmCommand command = await GetInstallCommandAsync(tenantId, gatewayId, ct);
        return await ExecuteHelmAsync(tenantId, gatewayId, command, ct);
    }

    /// <summary>
    /// After a wg-easy install, re-applies the Istio gateway it targets so the gateway's
    /// LoadBalancer picks up the WireGuard UDP port. Returns null if no matching installed
    /// gateway exists.
    /// </summary>
    public async Task<HelmExecutionResult?> EnsureGatewayWireGuardPortAsync(
        Guid tenantId, Guid wgComponentId, CancellationToken ct = default)
    {
        Guid? gatewayId = await ResolveWireGuardGatewayIdAsync(tenantId, wgComponentId, ct);
        return gatewayId is null ? null : await ReapplyGatewayAsync(tenantId, gatewayId.Value, ct);
    }

    private async Task<string> SubstituteManifestPlaceholdersAsync(
        string manifestYaml, ClusterComponent component, CancellationToken ct)
    {
        CatalogEntry? catalog = ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);
        if (catalog is null)
            return manifestYaml;

        IEnumerable<ComponentFormField> placeholderFields = catalog.FormFields
            .Where(f => f.StoreAsSecret && f.ManifestPlaceholder != null);

        Guid tenantId = component.Cluster.TenantId;

        foreach (ComponentFormField field in placeholderFields)
        {
            string secretName = field.SecretName ?? field.Key;
            string? value = await vaultService.GetComponentSecretValueAsync(
                tenantId, component.Id, secretName, ct);

            // Fall back to the field's default when nothing was saved, so a placeholder
            // (e.g. %%WG_ALLOWED_IPS%%) never leaks into the running config — important
            // for fields that have sensible defaults like the cluster CIDRs / DNS.
            if (string.IsNullOrEmpty(value))
                value = field.DefaultValue;

            if (!string.IsNullOrEmpty(value))
                manifestYaml = manifestYaml.Replace(field.ManifestPlaceholder!, value, StringComparison.Ordinal);
        }

        return manifestYaml;
    }

    private async Task<string?> InjectSecretsIntoValuesAsync(
        ClusterComponent component, CancellationToken ct)
    {
        // Look up the catalog entry to know which fields are secret-backed.

        CatalogEntry? catalog = ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);

        if (catalog is null)
        {
            return component.HelmValues;
        }

        List<ComponentFormField> secretFields = catalog.FormFields
            .Where(f => f.StoreAsSecret)
            .ToList();

        if (secretFields.Count == 0)
        {
            return component.HelmValues;
        }

        // Retrieve each secret from the vault and build a path → value dictionary.
        // If a secret is missing from the vault but exists in the component's HelmValues
        // (e.g. imported release), extract it and store it in the vault so future
        // operations don't lose it.

        Guid tenantId = component.Cluster.TenantId;
        Dictionary<string, string> secretPathValues = new();

        foreach (ComponentFormField field in secretFields)
        {
            string secretName = field.SecretName ?? field.Key;
            string? secretValue = await vaultService.GetComponentSecretValueAsync(
                tenantId, component.Id, secretName, ct);

            if (string.IsNullOrEmpty(secretValue) && !string.IsNullOrWhiteSpace(component.HelmValues))
            {
                // Secret missing from vault — try to recover it from the stored Helm values.
                // This handles imported releases where secrets exist in the config but were
                // never stored in the vault.

                string? existingValue = YamlFormMerger.ExtractValue(component.HelmValues, field.YamlPath);

                if (!string.IsNullOrEmpty(existingValue))
                {
                    await vaultService.SetComponentSecretAsync(tenantId, component.Id, secretName, existingValue, ct);
                    secretValue = existingValue;
                }
            }

            if (!string.IsNullOrEmpty(secretValue))
            {
                secretPathValues[field.YamlPath] = secretValue;
            }
        }

        if (secretPathValues.Count == 0)
        {
            return component.HelmValues;
        }

        // Merge secrets into the values YAML alongside any existing config.

        string baseYaml = component.HelmValues ?? "";
        return YamlFormMerger.MergeFormValues(baseYaml, secretPathValues);
    }

    /// <summary>
    /// Syncs all component secrets marked SyncToKubernetes=true to the cluster
    /// as Kubernetes Secret resources. Groups secrets by target K8s Secret name
    /// and namespace, then creates or updates each Secret resource via the K8s API.
    ///
    /// This is called after a successful install/upgrade so that the component's
    /// pods can mount or reference the secrets. Can also be triggered manually
    /// from the UI to re-sync after secret changes.
    /// </summary>
    public async Task<HelmExecutionResult> SyncComponentSecretsAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Load the component with its cluster to get kubeconfig and tenant ID.
        //
        // ⚠️ This one refuses by RETURNING a failure, not by throwing, unlike every other lookup
        // in this file. That is the contract its own test already pinned
        // (ComponentSecretSyncTests.Another_tenant_cannot_sync_this_components_secrets expects
        // Success == false), because the refusal used to come from the cluster seam further down
        // rather than from the row. Adding the predicate without matching the shape turned that
        // test red — the guard was right and the exception was not.

        ClusterComponent? component = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct);

        if (component is null)
        {
            return new HelmExecutionResult { Success = false, Output = "Component not found." };
        }

        // The tenant is the caller's. This method used to read it off the component's own cluster
        // row and explain, in a comment here, that the resulting check was vacuous because the
        // method "is reached by component id by design". All five callers had a tenant — the two
        // pages, the install orchestrator and StalwartService's apply — so the design was in the
        // signature. The local alias was also what hid the site from a grep: it read
        // ForAsync(tenantId, ...) while tenantId came from the row being checked.
        EntKube.Web.Services.Clusters.IClusterClient? clusterAccess =
            await clusterClients.ForAsync(tenantId, component.ClusterId, ct);

        if (clusterAccess is null)
        {
            return new HelmExecutionResult
            {
                Success = false,
                Output = "No kubeconfig stored for this cluster."
            };
        }

        // Retrieve all secrets for this component that are marked for K8s sync.

        List<VaultSecret> allSecrets = await db.Set<VaultSecret>()
            .Where(s => s.ComponentId == componentId && s.SyncToKubernetes)
            .ToListAsync(ct);

        // Build a lookup of secret name → FormField so we can apply transformations
        // (e.g. BcryptOnSync) before writing to the K8s Secret.
        CatalogEntry? catalog = ComponentCatalog.ResolveForComponent(component.Name, component.HelmChartName);
        Dictionary<string, ComponentFormField> secretFieldsByName = catalog?.FormFields
            .Where(f => f.StoreAsSecret)
            .ToDictionary(f => f.SecretName ?? f.Key, f => f, StringComparer.OrdinalIgnoreCase)
            ?? [];

        if (allSecrets.Count == 0)
        {
            return new HelmExecutionResult
            {
                Success = true,
                Output = "No secrets marked for Kubernetes sync."
            };
        }

        // Group secrets by their target K8s Secret name + namespace.
        // Multiple vault secrets can be keys in the same K8s Secret resource.

        IEnumerable<IGrouping<(string SecretName, string Namespace), VaultSecret>> groups = allSecrets
            .Where(s => !string.IsNullOrWhiteSpace(s.KubernetesSecretName))
            .GroupBy(s => (
                SecretName: s.KubernetesSecretName!,
                Namespace: s.KubernetesNamespace ?? component.Namespace ?? "default"
            ));

        List<string> results = [];

        // One action, one acknowledgment. This one scales with the data rather than being a fixed
        // two or three: each group is a namespace to ensure AND a Secret to write, so a component
        // with four target Secrets asked eight times for a single press of Sync.
        using IDisposable? operation = gate?.BeginOperation("sync a component's secrets to its cluster");

        foreach (IGrouping<(string SecretName, string Namespace), VaultSecret> group in groups)
        {
            string k8sSecretName = group.Key.SecretName;
            string ns = group.Key.Namespace;

            // Ensure the namespace exists before writing the secret.
            // The pod needs the secret at startup, which may be before Helm creates the namespace.
            await clusterAccess.EnsureNamespaceAsync(ns, ct);

            // Decrypt each value and put it in the manifest, base64-encoded.
            //
            // The old form staged one temp file per value and passed --from-file, to keep values
            // out of the argument list. The reasons were worth keeping and the manifest keeps them
            // better: RunProcessAsync passed one argument STRING which .NET split itself, so a
            // value with a space became several arguments and a value with a double quote had the
            // quote eaten and the rest of the command line swallowed into it — a Secret that
            // applies cleanly while holding the wrong password. Process arguments are also
            // world-readable in `ps`. Base64 contains no spaces and no quotes, and goes in a file
            // the seam writes 0600, so none of that is reachable.
            //
            // It is still NEVER --from-literal, which is what those reasons were really about.
            Dictionary<string, string> values = [];

            foreach (VaultSecret vaultSecret in group)
            {
                string? plainValue = await vaultService.GetComponentSecretValueAsync(
                    tenantId, componentId, vaultSecret.Name, ct);

                if (plainValue is null)
                {
                    continue;
                }

                // If the catalog field requests bcrypt transformation, hash the
                // plaintext before writing it to the K8s Secret. The vault retains
                // the original plaintext so it can be revealed in the UI.
                if (secretFieldsByName.TryGetValue(vaultSecret.Name, out ComponentFormField? field)
                    && field.BcryptOnSync)
                {
                    plainValue = BCrypt.Net.BCrypt.HashPassword(plainValue, workFactor: 12);
                }

                values[vaultSecret.Name] = plainValue;
            }

            if (values.Count == 0)
            {
                continue;
            }

            try
            {
                // Replace, not apply: these Secrets carry no last-applied annotation, so an apply
                // would merge and a key removed from the component's configuration would survive
                // in the cluster. The managed-by labels are in the manifest, which is what the
                // separate `kubectl label` call used to do — best-effort, so a Secret could be
                // written and left unlabelled for the deployment importer to re-adopt.
                await clusterAccess.ReplaceSecretAsync(
                    k8sSecretName, ns,
                    VaultService.BuildSecretManifest(k8sSecretName, ns, "Opaque", values),
                    $"Sync {values.Count} secret key(s) into '{k8sSecretName}' in {ns}",
                    ct);

                results.Add($"✓ Secret '{k8sSecretName}' synced to namespace '{ns}' ({group.Count()} keys)");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                results.Add($"✗ Secret '{k8sSecretName}' failed: {ex.Message}");
            }
        }

        bool allSucceeded = results.All(r => r.StartsWith("✓"));

        return new HelmExecutionResult
        {
            Success = allSucceeded,
            Output = string.Join("\n", results)
        };
    }

    /// <summary>
    /// Executes a Helm or kubectl command against a cluster using the stored kubeconfig.
    /// For Helm operations: runs helm CLI with repo add, upgrade --install, or uninstall.
    /// <summary>
    /// Whether a manifest document actually declares a Kubernetes object, as opposed to being empty,
    /// whitespace, comments, or document separators. Deliberately a cheap textual check rather than a YAML
    /// parse: this runs on the apply path, and the only question is "is there anything here at all".
    /// </summary>
    public static bool ContainsKubernetesObjects(string? manifestYaml)
    {
        if (string.IsNullOrWhiteSpace(manifestYaml)) return false;

        foreach (string raw in manifestYaml.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#')) continue;
            if (line is "---" or "...") continue;
            return true;
        }
        return false;
    }

    /// For Manifest operations: runs kubectl apply/delete with the YAML content.
    /// Writes a temporary kubeconfig file, runs the CLI, and cleans up.
    /// </summary>
    public async Task<HelmExecutionResult> ExecuteHelmAsync(
        Guid tenantId, Guid componentId, HelmCommand command, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Load the cluster with its kubeconfig so we can authenticate.

        ClusterComponent component = await db.ClusterComponents
            .Include(c => c.Cluster)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        // The tenant is the caller's. It was component.Cluster.TenantId — read off the row whose
        // id was handed to the same call, so the predicate could not fail.
        EntKube.Web.Services.Clusters.IClusterClient? clusterAccess =
            await clusterClients.ForAsync(tenantId, component.ClusterId, ct);

        if (clusterAccess is null)
        {
            return new HelmExecutionResult
            {
                Success = false,
                Output = "No kubeconfig stored for this cluster."
            };
        }

        // No kubeconfig on disk here any more. It survived this long for two kubectl helpers the
        // seam could not express — an apply from a URL, and a log tail for one container of a
        // multi-container pod — and both are seam operations now, so the credential does not
        // enter this method at all.

        // Every install, upgrade, re-apply and subchart of a component reaches the cluster through here, so
        // this is where a location Istio has retired gives way to its replacement: the chart from Istio's new
        // repository, istiod's images from Docker Hub. A component registered before the move still remembers
        // the old bucket, and without this its next apply would fail to fetch the chart — or bring istiod
        // back up without a hub, pulling from a registry that answers 403. See IstioReleaseLocations.
        IstioReleaseLocations.MoveOffRetiredLocations(command);

        // Route to the appropriate executor based on operation type.

        if (command.Operation == "noop")
        {
            return new HelmExecutionResult { Success = true, Output = "No action taken (CRD bundles are not uninstalled automatically)." };
        }

        if (command.Operation is "kubectl-apply" or "kubectl-delete")
        {
            return await ExecuteKubectlAsync(command, clusterAccess, ct);
        }

        if (command.Operation == "kubectl-apply-url")
        {
            return await ExecuteKubectlUrlAsync(command, clusterAccess, ct);
        }

        return await ExecuteHelmCliAsync(command, clusterAccess, ct);
    }

    /// <summary>
    /// Applies or deletes a raw YAML manifest against an arbitrary cluster.
    /// Used by VpnService to push StrongSwan ConfigMap and Secret.
    /// </summary>
    public async Task<HelmExecutionResult> ApplyRawManifestAsync(
        Guid tenantId, KubernetesCluster cluster, string manifestYaml, bool delete = false,
        CancellationToken ct = default)
    {
        EntKube.Web.Services.Clusters.IClusterClient? clusterAccess =
            await clusterClients.ForAsync(tenantId, cluster.Id, ct);

        if (clusterAccess is null)
            return new HelmExecutionResult { Success = false, Output = "No kubeconfig stored for this cluster." };

        try
        {
            // Both halves go through the seam now, which is also what brings them inside the
            // acknowledgment gate — this was applying and deleting customer resources with nobody
            // asked, because it spawned its own kubectl.
            string output = delete
                ? await clusterAccess.DeleteManifestSetAsync(manifestYaml, ct: ct)
                : await clusterAccess.ApplyManifestAsync(manifestYaml, ct);

            return new HelmExecutionResult { Success = true, Output = output };
        }
        catch (Exception ex)
        {
            // The caller (VpnService) inspects the result rather than catching.
            return new HelmExecutionResult { Success = false, Output = ex.Message };
        }
    }

    /// <summary>How many times a manifest is applied while an admission webhook is still starting.</summary>
    public const int WebhookRetryAttempts = 24;

    /// <summary>How long to wait between those attempts. Two minutes in all; tests set it to zero.</summary>
    public TimeSpan WebhookRetryPause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether an apply failed only because the admission webhook that must approve it is not
    /// answering yet: nothing listening, no endpoints, or a serving certificate the API server has
    /// not been told about. All three pass by themselves seconds after the operator's pod starts.
    /// A webhook that answered and said no is a different thing, and is never retried.
    /// </summary>
    public static bool IsWebhookNotUpYet(string error) =>
        error.Contains("failed calling webhook", StringComparison.OrdinalIgnoreCase)
        && (error.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
            || error.Contains("no endpoints available", StringComparison.OrdinalIgnoreCase)
            || error.Contains("certificate signed by unknown authority", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Applies a manifest, and applies it again for a while if the only thing in the way is an
    /// admission webhook that has not started answering.
    ///
    /// A blueprint installs an operator in one step and applies a resource it validates in the
    /// next. The operator's pod reports Ready a few seconds before its webhook listens (seen with
    /// MetalLB on a Talos cluster), and without this the second step fails on timing alone.
    /// </summary>
    private async Task<string> ApplyWaitingForWebhooksAsync(
        EntKube.Web.Services.Clusters.IClusterClient clusterAccess, string manifest, string ns, string summary,
        CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await clusterAccess.ApplyManifestInNamespaceAsync(manifest, ns, summary, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException
                && attempt < WebhookRetryAttempts && IsWebhookNotUpYet(e.Message))
            {
                // Not an answer, just nobody home yet. Give it a moment and ask again.
                await Task.Delay(WebhookRetryPause, ct);
            }
        }
    }

    /// <summary>
    /// Applies or deletes Kubernetes manifests using kubectl.
    /// The manifest YAML is written to a temp file and applied/deleted.
    /// </summary>
    private async Task<HelmExecutionResult> ExecuteKubectlAsync(
        HelmCommand command, EntKube.Web.Services.Clusters.IClusterClient clusterAccess,
        CancellationToken ct)
    {
        if (!command.HasValues || string.IsNullOrWhiteSpace(command.ValuesYaml))
        {
            return new HelmExecutionResult
            {
                Success = false,
                Output = "No manifest YAML content to apply."
            };
        }

        string ns = command.Namespace ?? "";

        try
        {
            // The namespace is a DEFAULT for documents that do not name one, which is what a
            // Manifest-type component's YAML relies on — and it is why this goes through the
            // namespace-aware apply rather than the plain one.
            bool apply = command.Operation == "kubectl-apply";
            string summary = $"{(apply ? "Apply" : "Delete")} manifests for {command.ReleaseName}"
                           + (ns.Length > 0 ? $" in {ns}" : "");

            string output = apply
                ? await ApplyWaitingForWebhooksAsync(clusterAccess, command.ValuesYaml, ns, summary, ct)
                : await clusterAccess.DeleteManifestSetAsync(command.ValuesYaml, ns, summary, ct);

            return new HelmExecutionResult { Success = true, Output = output };
        }
        catch (OperationCanceledException)
        {
            // Includes an operator cancelling at the gate. Reporting that as a failed install
            // would put "cancelled by operator" in front of them as an error.
            throw;
        }
        catch (Exception ex)
        {
            // Every caller on this path reads the result rather than catching.
            return new HelmExecutionResult { Success = false, Output = ex.Message };
        }
    }

    /// <summary>
    /// Applies a remote manifest URL directly via kubectl apply -f &lt;url&gt;.
    /// Used for components like Gateway API CRDs where the authoritative source
    /// is a GitHub release manifest rather than a Helm chart.
    /// </summary>
    /// <summary>
    /// HTTPRoutes a component used to create from its own manifest, before its hostname was
    /// registered as an ExternalRoute. They are deleted on the next route apply: nothing else
    /// removes them, and a leftover hand-written route keeps serving the hostname on whatever
    /// listener it can still reach.
    ///
    /// Matched on component name rather than catalog key because that is what a ClusterComponent
    /// carries — <see cref="ComponentCatalog.ToRegistration"/> sets Name to the catalog key.
    /// </summary>
    private static IEnumerable<string> LegacyManifestRouteNames(ClusterComponent component) =>
        string.Equals(component.Name, "wg-easy", StringComparison.OrdinalIgnoreCase)
            ? ["wg-easy-ui"]
            : [];

    /// <summary>
    /// The hostnames an AppRoute already speaks for.
    ///
    /// Compared case-insensitively because DNS is: an operator who types <c>Flow.example.com</c>
    /// into one form and <c>flow.example.com</c> into the other has described one hostname twice,
    /// and both descriptions land on the same generated object name.
    /// </summary>
    public static IReadOnlySet<string> HostnamesOwnedByAppRoutes(IEnumerable<AppRoute> appRoutes) =>
        appRoutes.Select(r => r.Hostname).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether applying this ExternalRoute's HTTPRoute would destroy an AppRoute's routing.
    ///
    /// It would, if they describe the same hostname. An AppRoute renders one rule per path — the
    /// rewrites that put <c>/gateway</c> in front of one service and <c>/engine</c> in front of
    /// another — while an ExternalRoute can only say "this whole host goes to this one service".
    /// Both are named <c>ToListenerName(hostname) + "-route"</c>, so they are not two routes: they
    /// are two descriptions of one object, and the one applied last is the one that survives.
    ///
    /// A passthrough ExternalRoute is exempt: it renders a TLSRoute, a different kind, which
    /// shares the name but never overwrites an HTTPRoute.
    /// </summary>
    public static bool WouldOverwriteAppRoute(ExternalRoute route, IReadOnlySet<string> appRouteHostnames) =>
        route.TlsMode != TlsMode.Passthrough && appRouteHostnames.Contains(route.Hostname);

    /// <summary>
    /// Applies all ExternalRoute resources for a component to its cluster via kubectl.
    /// Generates an HTTPRoute + Certificate manifest for each route and applies them.
    /// Safe to call repeatedly — kubectl apply is idempotent.
    /// </summary>
    public async Task<HelmExecutionResult> ApplyExternalRoutesAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Load the full cluster (all components + their routes) so the Gateway manifest
        // covers every exposed hostname — not just this component's routes.
        ClusterComponent component = await db.ClusterComponents
            .Include(c => c.Cluster)
                .ThenInclude(cl => cl.Components)
                    .ThenInclude(comp => comp.ExternalRoutes)
            .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        List<ExternalRoute> allRoutes = [];
        List<(string OldName, string Namespace)> orphanedRoutes = [];

        foreach (ClusterComponent comp in component.Cluster.Components)
        {
            foreach (ExternalRoute r in comp.ExternalRoutes)
            {
                r.Component = comp;
                // Compute the old service-name-based route name before fixing — if it differs
                // from the new hostname-based name, the old HTTPRoute is orphaned in the cluster.
                string oldRouteName = r.ServiceName + "-route";
                string newRouteName = ExternalRouteService.ToListenerName(r.Hostname) + "-route";
                if (!string.Equals(oldRouteName, newRouteName, StringComparison.Ordinal))
                    orphanedRoutes.Add((oldRouteName, comp.Namespace ?? "default"));

                // wg-easy used to ship its own HTTPRoute inside the component manifest, under a
                // name derived from neither the service nor the hostname. Applying the replacement
                // route does not remove it, and while it survives it keeps the hostname answering
                // on the port-80 listener in cleartext — the exact thing the replacement fixes.
                foreach (string legacyName in LegacyManifestRouteNames(comp))
                {
                    orphanedRoutes.Add((legacyName, comp.Namespace ?? "default"));
                }

                FixRouteServiceName(r, comp);
            }
            allRoutes.AddRange(comp.ExternalRoutes);
        }

        // Persist any service-name corrections to the DB so subsequent applies don't re-add orphans.
        await db.SaveChangesAsync(ct);

        if (allRoutes.Count == 0)
        {
            return new HelmExecutionResult { Success = true, Output = "" };
        }

        EntKube.Web.Services.Clusters.IClusterClient? clusterAccess =
            await clusterClients.ForAsync(tenantId, component.ClusterId, ct);

        if (clusterAccess is null)
        {
            return new HelmExecutionResult { Success = false, Output = "No kubeconfig stored for this cluster." };
        }

        (string gatewayName, string gatewayNamespace) = ExternalRouteService.ResolveGateway(
            component.Cluster.Components);

        // Include enabled AppRoutes on this cluster so the Gateway HTTPS listener list is
        // complete — applying ExternalRoutes must not drop AppRoute listeners.
        List<AppRoute> appRoutes = await db.AppRoutes
            .Include(r => r.ClientCaBundle!)
                .ThenInclude(b => b.Certificates)
            // The namespaces behind these routes have to be labelled before the Gateway lands,
            // or the listeners' namespace selector detaches them.
            .Include(r => r.DeploymentRoutes)
                .ThenInclude(dr => dr.AppDeployment)
            .Where(r => r.IsEnabled && r.DeploymentRoutes.Any(dr =>
                dr.IsEnabled && dr.AppDeployment.ClusterId == component.Cluster.Id))
            .ToListAsync(ct);

        string gatewayClass = ExternalRouteService.ResolveGatewayClass(component.Cluster.Components);

        // Published VM hostnames: their listeners and certificates are the Gateway's, so they are listed
        // here too, or re-applying component routes would take every VM hostname offline. Only the
        // listener — their HTTPRoutes are not rendered by this method (see ApplyVmRouteAsync).
        List<VmRoute> vmRoutes = await db.VmRoutes
            .Where(r => r.TenantId == tenantId && r.ClusterId == component.Cluster.Id && r.Kind == VmRouteKind.Http)
            .ToListAsync(ct);

        // Gateway resource (HTTPS listeners + HTTP redirect + per-hostname Certificates
        // in the gateway namespace so the Gateway's certificateRefs can resolve them).
        string gatewayYaml = ExternalRouteService.GenerateGatewayYaml(
            gatewayName, gatewayNamespace,
            [.. allRoutes, .. vmRoutes.Select(r => VmRouteService.ToGatewayRoute(r, gatewayName, gatewayNamespace))],
            appRoutes, gatewayClass: gatewayClass);

        // A hostname can end up described twice: once as an AppRoute — one rule per path, with
        // the rewrites that put /gateway in front of one service and /engine in front of another —
        // and once as an ExternalRoute, which only knows how to say "this whole host goes to this
        // one service". Both generators name the object ToListenerName(hostname) + "-route", so
        // they are not two routes at all: they are two descriptions fighting over one object, and
        // whichever applied last wins.
        //
        // That fight is not hypothetical here. This method re-applies every ExternalRoute on the
        // cluster, so installing any unrelated component flattens such a hostname to a single
        // catch-all backend, and every path that backend does not serve starts answering 404 —
        // with nothing in the deploy that touched the app to explain it.
        //
        // The AppRoute is the fuller description and the post-deploy refresh re-applies it, so the
        // AppRoute owns the hostname and the ExternalRoute's flattened version is the one we drop.
        // Only its HTTPRoute is dropped: the hostname's Gateway listener is built from both lists
        // above and is unaffected, and a passthrough ExternalRoute produces a TLSRoute, a
        // different kind that never overwrites the AppRoute's HTTPRoute.
        IReadOnlySet<string> appRouteHostnames = HostnamesOwnedByAppRoutes(appRoutes);

        foreach (ExternalRoute skipped in allRoutes.Where(r => WouldOverwriteAppRoute(r, appRouteHostnames)))
        {
            // Worth saying out loud: the operator configured this ExternalRoute and it is
            // silently not being applied, which is only obvious once you know an AppRoute
            // already claims the hostname.
            logger.LogWarning(
                "Skipping HTTPRoute for ExternalRoute {Hostname}: an enabled AppRoute already "
                + "serves that hostname, and applying this route would replace its per-path "
                + "rules with a single backend.",
                skipped.Hostname);
        }

        // One route resource per remaining entry — HTTPRoute for terminated TLS, TLSRoute for
        // passthrough.
        IEnumerable<string> httpRoutes = allRoutes
            .Where(r => !WouldOverwriteAppRoute(r, appRouteHostnames))
            .Select(r =>
                r.TlsMode == TlsMode.Passthrough
                    // Catalog's own service, and it loaded the component graph on purpose, so it
                    // is the one caller that still passes the entity in.
                    ? ExternalRouteService.GenerateTlsRouteYaml(r, r.Component)
                    : ExternalRouteService.GenerateHttpRouteYaml(r, r.Component));

        List<string> documents = [gatewayYaml, .. httpRoutes];


        // On Istio, a backend port that serves TLS needs the gateway to originate TLS to it.
        // Without that the gateway connects in plaintext, the backend drops the connection and
        // the browser gets "upstream connect error ... reset reason: connection termination".
        // Nothing is emitted for services whose ports are all plaintext, so clusters that work
        // today are left exactly as they are.
        if (gatewayClass == "istio")
        {
            // Grouped by backend Service, not by route: one DestinationRule exists per
            // Service, so two routes onto the same Service would otherwise produce two
            // documents with the same name and the second would silently overwrite the
            // first — including its session affinity.
            //
            // A route that splits its hostname across several Services (Harbor: core and portal)
            // contributes each of them — a DestinationRule naming only the route's own backend
            // would leave the other half of the hostname without one, which is how a
            // TLS-serving backend ends up with the gateway connecting to it in plaintext.
            IEnumerable<IGrouping<(string Namespace, string Service), ExternalRoute>> byService = allRoutes
                .Where(r => r.TlsMode != TlsMode.Passthrough)
                .OrderBy(r => r.Hostname, StringComparer.Ordinal)
                .SelectMany(r => ExternalRouteService.BackendServiceNames(r, r.Component)
                    .Select(svc => (
                        Key: (Namespace: r.Component?.Namespace ?? "default", Service: svc),
                        Route: r)))
                .GroupBy(x => x.Key, x => x.Route);

            foreach (IGrouping<(string Namespace, string Service), ExternalRoute> group in byService)
            {
                List<KubeServicePort> ports = await GetServicePortsAsync(
                    clusterAccess, group.Key.Namespace, group.Key.Service, ct);

                string destinationRule = ExternalRouteService.GenerateBackendDestinationRuleYaml(
                    group.Key.Service, group.Key.Namespace, gatewayNamespace, ports, alwaysEmit: false,
                    sessionAffinity: SessionAffinitySpec.Merge(group.Select(SessionAffinitySpec.From)));

                if (destinationRule.Length > 0)
                {
                    documents.Add(destinationRule);
                }
            }
        }

        // Every namespace holding a route for this Gateway must carry the label its listeners
        // select on, and must carry it BEFORE the Gateway arrives — the alternative is a
        // window where the new listeners admit nothing and every hostname on the cluster 404s.
        // Additive and idempotent, so re-running costs nothing.
        HashSet<string> routeNamespaces = [
            .. vmRoutes.Select(r => r.Namespace),
            .. allRoutes
                .Select(r => r.Component?.Namespace)
                .Where(ns => !string.IsNullOrWhiteSpace(ns))
                .Select(ns => ns!),
            .. appRoutes
                .SelectMany(r => r.DeploymentRoutes)
                .Where(dr => dr.IsEnabled && dr.AppDeployment?.ClusterId == component.Cluster.Id)
                .Select(dr => dr.AppDeployment?.Namespace)
                .Where(ns => !string.IsNullOrWhiteSpace(ns))
                .Select(ns => ns!),
        ];

        // A strategic-merge patch is the additive equivalent of `kubectl label --overwrite`:
        // it adds this one label and leaves every other label on a namespace that belongs to a
        // customer application, not to EntKube.
        string namespaceLabelPatch = JsonSerializer.Serialize(new
        {
            metadata = new
            {
                labels = new Dictionary<string, string>
                {
                    [ExternalRouteService.RouteNamespaceLabel] = ExternalRouteService.RouteNamespaceLabelValue,
                },
            },
        });

        // One action, one acknowledgment: labelling each route namespace, removing the routes
        // that were renamed out from under their old names, and applying the Gateway with every
        // listener on it are one reconcile — and the count grows with the number of hostnames,
        // so this was the worst of them to press.
        using IDisposable? operation = gate?.BeginOperation("apply the external routes and the Gateway");

        foreach (string routeNs in routeNamespaces)
        {
            try
            {
                await clusterAccess.PatchStrategicAsync("namespace", routeNs, routeNs, namespaceLabelPatch, ct);
            }
            catch (Exception ex)
            {
                // As before: a namespace that cannot be labelled is one hostname that keeps
                // serving from a Gateway that already works. Aborting the reconcile over it
                // would hold back the other listeners for nothing.
                logger.LogWarning(ex,
                    "Could not label namespace {Namespace} for gateway route attachment", routeNs);
            }
        }

        string combinedYaml = string.Join("\n---\n", documents);

        // Delete orphaned service-name-based HTTPRoutes before applying hostname-based ones.
        foreach ((string oldName, string ns) in orphanedRoutes)
        {
            try
            {
                await clusterAccess.DeleteManifestAsync("httproute", oldName, ns, ct);
            }
            catch (Exception ex)
            {
                // An orphan that will not delete is a stale route, not a reason to leave the
                // live ones un-applied.
                logger.LogWarning(ex, "Could not delete orphaned HTTPRoute {Name} in {Namespace}",
                    oldName, ns);
            }
        }

        try
        {
            return new HelmExecutionResult
            {
                Success = true,
                Output = await clusterAccess.ApplyManifestAsync(combinedYaml, ct),
            };
        }
        catch (Exception ex)
        {
            // Every caller inspects the result rather than catching, so a failed apply stays a
            // failed result.
            return new HelmExecutionResult { Success = false, Output = ex.Message };
        }
    }

    private static async Task<HelmExecutionResult> ExecuteKubectlUrlAsync(
        HelmCommand command, EntKube.Web.Services.Clusters.IClusterClient clusterAccess,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command.ManifestUrl))
        {
            return new HelmExecutionResult
            {
                Success = false,
                Output = "No manifest URL configured for this component."
            };
        }

        // Server-side apply, always. A client-side `kubectl apply` stores the entire submitted
        // document in the kubectl.kubernetes.io/last-applied-configuration annotation, and an
        // annotation may not exceed 262144 bytes. The Gateway API HTTPRoute CRD is larger than
        // that on its own, so upgrading those CRDs client-side fails with:
        //
        //   The CustomResourceDefinition "httproutes.gateway.networking.k8s.io" is invalid:
        //   metadata.annotations: Too long: may not be more than 262144 bytes
        //
        // Worse than failing: it fails PARTWAY. The smaller CRDs in the same bundle apply
        // cleanly first, so the cluster is left with some resources at the new version and the
        // rest at the old one, while the component reports an error nobody reads as "your CRDs
        // are now mixed-version". Server-side apply writes no such annotation and has no
        // equivalent ceiling.
        //
        // --force-conflicts takes ownership of fields last written by a client-side apply. Without
        // it, the first server-side apply over a client-side-managed resource is rejected as a
        // field-manager conflict — which is exactly the state every existing install is in.
        return await clusterAccess.ApplyManifestFromUrlAsync(
            command.ManifestUrl!, $"Apply {command.ReleaseName} from {command.ManifestUrl}", ct,
            command.ManifestPatches);
    }

    /// <summary>
    /// Executes a Helm CLI command — handles repo add, upgrade --install, or uninstall.
    /// When no repo URL is configured for an existing release, extracts the chart
    /// from the Helm release secret on the cluster and uses it as a local chart path.
    /// </summary>
    private async Task<HelmExecutionResult> ExecuteHelmCliAsync(
        HelmCommand command, EntKube.Web.Services.Clusters.IClusterClient clusterAccess,
        CancellationToken ct)
    {
        // Build the helm command arguments.

        List<string> args = [command.Operation];
        int chartRefIndex = -1;

        if (command.Operation == "uninstall")
        {
            args.Add(command.ReleaseName);
        }
        else
        {
            args.Add(command.ReleaseName);
            if (!string.IsNullOrWhiteSpace(command.ChartReference))
            {
                chartRefIndex = args.Count;
                args.Add(command.ChartReference);
            }
        }

        if (!string.IsNullOrWhiteSpace(command.Namespace))
        {
            args.Add("--namespace");
            args.Add(command.Namespace);

            if (command.Operation != "uninstall")
            {
                args.Add("--create-namespace");
            }
        }

        if (!string.IsNullOrWhiteSpace(command.Version))
        {
            args.Add("--version");
            args.Add(command.Version);
        }

        // If there are custom values, write them to a temp file.

        string? tempValuesFile = null;
        string? tempChartDir = null;

        try
        {
            if (command.HasValues && !string.IsNullOrWhiteSpace(command.ValuesYaml))
            {
                tempValuesFile = Path.Combine(Path.GetTempPath(), $"entkube-values-{Guid.NewGuid()}.yaml");
                await SecretFile.WriteAsync(tempValuesFile, command.ValuesYaml, ct);
                args.Add("--values");
                args.Add(tempValuesFile);
            }

            // No --kubeconfig here any more: the seam appends its own. Leaving this in handed
            // helm the flag twice, which a test caught.
            if (!command.NoWait)
            {
                args.Add("--wait");
                args.Add("--timeout");
                args.Add(command.Timeout);
            }

            // If there's a repo URL, add the repo first and resolve the chart reference.
            //
            // OCI registries are the exception: they are NOT chart repositories and `helm repo add` on one
            // fails with "not a valid chart repository or cannot be reached ... invalid reference". A chart
            // in a registry is addressed directly as oci://<registry>/<path>/<chart> with --version, which
            // is exactly the reference already built above — so for OCI there is nothing to add and nothing
            // to rewrite, and doing either is what breaks the install.
            bool isOciRepo = command.RepoUrl?.StartsWith("oci://", StringComparison.OrdinalIgnoreCase) == true;

            if (isOciRepo && command.Operation != "uninstall")
            {
                // A private registry needs an authenticated helm session before the chart can be pulled.
                // Anonymous pull works for public registries, so this is best-effort: an unconfigured
                // registry is not an error here, it is simply one we have no credentials for. When the pull
                // then fails on 401, the helm error says so plainly, which is more useful than refusing up
                // front on a registry that might not have needed credentials at all.
                await EnsureOciRegistryLoginAsync(command.RepoUrl!, ct);
            }

            if (!string.IsNullOrWhiteSpace(command.RepoUrl) && command.Operation != "uninstall" && !isOciRepo)
            {
                string repoName = $"entkube-{command.ReleaseName}";

                // repo add/update are local operations — no kubeconfig needed or wanted.
                HelmExecutionResult repoAddResult = await RunProcessAsync(
                    "helm", $"repo add {repoName} {command.RepoUrl} --force-update", ct);
                if (!repoAddResult.Success)
                {
                    return new HelmExecutionResult
                    {
                        Success = false,
                        Output = $"Failed to add Helm repo '{repoName}' ({command.RepoUrl}):\n{repoAddResult.Output}"
                    };
                }

                await RunProcessAsync("helm", $"repo update {repoName}", ct);

                // Replace the chart reference with repo/chart format.
                if (chartRefIndex >= 0)
                {
                    args[chartRefIndex] = $"{repoName}/{command.ChartReference!.Split('/').Last()}";
                }
            }
            else if (string.IsNullOrWhiteSpace(command.RepoUrl)
                     && !isOciRepo
                     && command.Operation != "uninstall"
                     && !string.IsNullOrWhiteSpace(command.ChartReference)
                     && !command.ChartReference.Contains('/')
                     && !command.ChartReference.StartsWith("oci://", StringComparison.OrdinalIgnoreCase))
            {
                // No repo URL and the chart reference is a bare name (e.g. "kube-prometheus-stack").
                // Extract the chart from the existing Helm release secret on the cluster
                // so we can use it as a local chart directory for the upgrade.

                tempChartDir = await ExtractChartFromReleaseAsync(
                    clusterAccess, command.ReleaseName, command.Namespace, ct);

                if (tempChartDir is not null && chartRefIndex >= 0)
                {
                    args[chartRefIndex] = tempChartDir;
                }
            }

            // Ensure the namespace carries the default LimitRange before installing, so any
            // pod the chart creates without its own resources (subchart pods, Helm hook Jobs,
            // injected sidecars) is admitted with defaults on clusters that require limits.
            if (command.Operation != "uninstall" && !string.IsNullOrWhiteSpace(command.Namespace))
            {
                await EnsureNamespaceDefaultsAsync(command.Namespace, clusterAccess, ct);

                // A component that works on the host itself (a speaker on the host network, a
                // storage engine mounting host paths) is refused by a cluster that enforces the
                // baseline level everywhere, which Talos does. Its namespace has to say it admits
                // such pods before the chart creates the first one.
                if (command.NamespacePodSecurity is not null)
                {
                    await clusterAccess.ApplyManifestAsync(
                        NamespaceAdmitting(command.Namespace, command.NamespacePodSecurity), ct);
                }
            }

            // Through the seam: the credential is supplied there and the acknowledgment is raised
            // there. Until now this was the component installer running helm as its own process,
            // which meant installing, upgrading or removing any catalog component on any cluster
            // never reached the gate at all — and left nothing for the recorder to record, because
            // nothing asked.
            //
            // The verb leads `args`, so it is split off here for the gate to name.
            HelmExecutionResult result = await clusterAccess.RunHelmAsync(
                new EntKube.Web.Services.Clusters.HelmInvocation(
                    Verb: args[0],
                    ReleaseName: command.ReleaseName,
                    Namespace: command.Namespace ?? "",
                    Arguments: args.Skip(1).ToList(),
                    Summary: DescribeHelmCommand(command)),
                ct);

            // "Error: context deadline exceeded" is the whole of what helm says when --wait runs out,
            // and on its own it names nothing: not the resource, not the reason, not even that waiting
            // was the problem. For a chart like Harbor — seven workloads, several PVCs, an external
            // database — that leaves an operator with a failed release and nowhere to start. The
            // cluster still holds the answer at this moment, so take it while it is there.
            if (!result.Success
                && command.Operation != "uninstall"
                && !string.IsNullOrWhiteSpace(command.Namespace)
                && LooksLikeWaitTimeout(result.Output))
            {
                string stalled = await DescribeStalledWorkloadsAsync(
                    command.Namespace!, clusterAccess, ct);

                if (!string.IsNullOrWhiteSpace(stalled))
                {
                    result.Output = $"{result.Output.TrimEnd()}\n\n{stalled}";
                }
            }

            return result;
        }
        finally
        {
            if (tempValuesFile is not null && File.Exists(tempValuesFile))
            {
                File.Delete(tempValuesFile);
            }

            if (tempChartDir is not null && Directory.Exists(tempChartDir))
            {
                Directory.Delete(tempChartDir, recursive: true);
            }
        }
    }

    /// <summary>
    /// What an operator is asked to acknowledge before a release changes.
    ///
    /// <para>Supplied because the gate's own fallback for a Helm verb is the bare words "Helm
    /// manifest", which names neither the release nor the cluster — and an install of a catalog
    /// component replaces whole workloads, so it is worth naming the chart and version an
    /// operator would want to recognise.</para>
    /// </summary>
    private static string DescribeHelmCommand(HelmCommand command)
    {
        string where = string.IsNullOrWhiteSpace(command.Namespace) ? "" : $" in {command.Namespace}";

        if (command.Operation == "uninstall")
        {
            return $"helm uninstall {command.ReleaseName}{where} (removes all release resources)";
        }

        string chart = string.IsNullOrWhiteSpace(command.ChartReference)
            ? ""
            : $" ({command.ChartReference}"
              + (string.IsNullOrWhiteSpace(command.Version) ? "" : $"@{command.Version}") + ")";

        return $"helm {command.Operation} {command.ReleaseName}{chart}{where}";
    }

    /// <summary>
    /// Logs helm into an OCI registry when credentials for that host are configured, so a chart in a
    /// private registry can be pulled.
    ///
    /// Credentials come from the <c>Helm:Registries</c> configuration section, keyed by host:
    /// <code>Helm__Registries__entit_azurecr_io__Username</code> (dots in the host become underscores,
    /// because a configuration key cannot contain a colon-delimited segment with dots in every provider).
    /// Nothing happens when the host is not configured — public registries need no login, and refusing to
    /// proceed would break them.
    ///
    /// The login is written to helm's own config and persists for the life of the container, so repeating
    /// it per install costs one cheap call and keeps the code stateless — which matters because the
    /// management plane is a container that can be replaced at any time.
    /// </summary>
    private async Task EnsureOciRegistryLoginAsync(string repoUrl, CancellationToken ct)
    {
        string host;
        try
        {
            host = new Uri(repoUrl).Host;
        }
        catch (UriFormatException)
        {
            return;   // malformed URL; the helm command itself will report it far more clearly
        }

        if (string.IsNullOrEmpty(host) || !LoggedInRegistries.TryAdd(host, 0)) return;

        string keyed = host.Replace('.', '_');
        string? username = configuration[$"Helm:Registries:{keyed}:Username"];
        string? password = configuration[$"Helm:Registries:{keyed}:Password"];

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogDebug(
                "No helm credentials configured for OCI registry {Host}; attempting an anonymous pull. "
                + "Set Helm__Registries__{Keyed}__Username and __Password if it is private.", host, keyed);
            return;
        }

        // Password on stdin, never in the argument list — process arguments are readable by any process
        // on the host and routinely land in logs.
        HelmExecutionResult result = await RunProcessAsync(
            "helm", $"registry login {host} --username {username} --password-stdin", ct, stdin: password);

        if (result.Success)
        {
            logger.LogInformation("Logged helm in to OCI registry {Host}.", host);
        }
        else
        {
            // Not fatal: the pull may still succeed anonymously, and if it does not, helm's own error is
            // the one worth surfacing.
            LoggedInRegistries.TryRemove(host, out _);   // let the next install retry the login
            logger.LogWarning("helm registry login for {Host} failed: {Output}", host, result.Output);
        }
    }

    /// <summary>
    /// Name of the image-pull Secret EntKube creates and maintains in a release namespace.
    /// Fixed rather than configurable: EntKube owns this Secret, and a name an operator could change is a
    /// name that drifts out of step with the <c>imagePullSecrets</c> value written alongside it.
    /// </summary>
    public const string ManagedPullSecretName = "entkube-registry";

    /// <summary>The values path EntKube writes its managed pull secret into.</summary>
    public const string PullSecretPath = "imagePullSecrets.0.name";

    /// <summary>
    /// True when the values name a pull secret the operator chose. EntKube's own
    /// <see cref="ManagedPullSecretName"/> is not a choice: it reaches stored values when a release
    /// EntKube installed is imported back (the release's values carry it), and treating it as the
    /// operator's would stop EntKube refreshing that Secret, so a rotated credential never reaches the
    /// cluster and a deleted one is never recreated.
    /// </summary>
    public static bool NamesOperatorChosenPullSecret(string? valuesYaml)
    {
        string? name = YamlFormMerger.ExtractValue(valuesYaml ?? "", PullSecretPath);
        return !string.IsNullOrWhiteSpace(name)
            && !string.Equals(name, ManagedPullSecretName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ensures the cluster can pull an EntKube-published image, by creating a <c>dockerconfigjson</c>
    /// Secret in the release namespace from EntKube's own registry credentials.
    ///
    /// This is a different pull from the one EntKube makes for the chart. The <b>kubelet in the managed
    /// cluster</b> fetches the image, so EntKube's registry session does not help it — the cluster needs
    /// its own credential, and without one the chart installs cleanly and every pod then sits in
    /// ImagePullBackOff. Requiring an operator to hand-build that Secret per cluster is exactly the kind of
    /// step this platform exists to remove, so it is created from the same configuration that already
    /// authenticates the chart pull.
    ///
    /// <para>Does nothing when no credentials are configured for the host. That is the correct behaviour
    /// for a public registry — every third-party component in the catalog pulls anonymously — and it means
    /// publishing these images publicly later needs no code change, only the credentials removed.</para>
    ///
    /// Returns the Secret's name when one was ensured, so the caller can reference it in the chart values.
    /// </summary>
    private async Task<string?> EnsureImagePullSecretAsync(
        Guid tenantId, ClusterComponent component, CatalogEntry? catalog, CancellationToken ct)
    {
        string? host = catalog?.ImageRegistryHost;
        if (string.IsNullOrWhiteSpace(host)) return null;

        string keyed = host.Replace('.', '_');
        string? username = configuration[$"Helm:Registries:{keyed}:Username"];
        string? password = configuration[$"Helm:Registries:{keyed}:Password"];

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogDebug(
                "No registry credentials configured for {Host}; assuming its images pull anonymously. "
                + "Set Helm__Registries__{Keyed}__Username and __Password if they do not.", host, keyed);
            return null;
        }

        string ns = component.Namespace ?? "default";

        // The docker config the kubelet reads. "auth" is the base64 of user:password, which is what the
        // Docker credential format expects — username/password alone are not enough for some registries.
        string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        string dockerConfig = JsonSerializer.Serialize(new
        {
            auths = new Dictionary<string, object>
            {
                [host] = new { username, password, auth },
            },
        });

        string manifest = $"""
            apiVersion: v1
            kind: Secret
            metadata:
              name: {ManagedPullSecretName}
              namespace: {ns}
              labels:
                app.kubernetes.io/managed-by: entkube
            type: kubernetes.io/dockerconfigjson
            data:
              .dockerconfigjson: {Convert.ToBase64String(Encoding.UTF8.GetBytes(dockerConfig))}
            """;

        EntKube.Web.Services.Clusters.IClusterClient? cluster =
            await clusterClients.ForAsync(tenantId, component.ClusterId, ct);

        if (cluster is null) return null;

        try
        {
            // The Secret has to exist before Helm creates the pods that reference it, and the
            // namespace before the Secret. Both are idempotent.
            await cluster.EnsureNamespaceAsync(ns, ct);

            // ReplaceSecretAsync rather than an apply: these Secrets carry no last-applied
            // annotation, so a plain apply MERGES and a key removed from the configuration would
            // stay in the cluster. For a revoked registry credential that is the one outcome that
            // must not happen. The seam supplies the kubeconfig and redacts the values in the
            // acknowledgment, so neither the credential nor a temp file passes through here.
            await cluster.ReplaceSecretAsync(
                ManagedPullSecretName, ns, manifest,
                $"Image-pull credential for {host} in {ns}", ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not fatal: a pull secret may already exist by another name, or the registry may
            // permit anonymous pulls after all. Helm's own failure is the more useful one to
            // surface. The seam reports failure by throwing, where kubectl reported it as an
            // exit code — so this catch is where that check used to be.
            logger.LogWarning(ex,
                "Could not create the image-pull Secret {Secret} in {Namespace}",
                ManagedPullSecretName, ns);
            return null;
        }

        logger.LogInformation(
            "Ensured image-pull Secret {Secret} in {Namespace} for registry {Host}.",
            ManagedPullSecretName, ns, host);
        return ManagedPullSecretName;
    }

    /// <summary>
    /// Ensures the target namespace exists and carries the EntKube default LimitRange.
    /// The LimitRange injects CPU/memory <c>defaultRequest</c> and <c>default</c> (limit)
    /// values into every container that doesn't set its own, so pods are admitted on
    /// clusters that enforce resource limits — including subchart pods, Helm hook Jobs and
    /// injected sidecars that per-chart Helm values can't reach. Applied before the install
    /// so pods created during --wait pass admission. Idempotent (kubectl apply).
    /// </summary>
    /// <summary>
    /// Puts the default LimitRange on a namespace before anything is installed into it.
    ///
    /// <para>Through the seam, which is what brings it inside the acknowledgment gate: these are
    /// the only two <em>mutations</em> moved in this batch, and so the only two whose gate
    /// exposure actually changes. A second install of the same component re-applies an identical
    /// LimitRange, and the gate's clean-dry-run path means nobody is asked about a no-op.</para>
    /// </summary>
    /// <summary>
    /// The namespace as a manifest that enforces the given pod security level, for the components
    /// whose pods a stricter namespace would refuse. Applied on top of a namespace that already
    /// exists, it only adds the label.
    /// </summary>
    public static string NamespaceAdmitting(string ns, string podSecurity) => $$"""
        apiVersion: v1
        kind: Namespace
        metadata:
          name: {{ns}}
          labels:
            pod-security.kubernetes.io/enforce: {{podSecurity}}
        """;

    private static async Task EnsureNamespaceDefaultsAsync(
        string ns, EntKube.Web.Services.Clusters.IClusterClient clusterAccess, CancellationToken ct)
    {
        // Create the namespace up front (helm --create-namespace would otherwise make it,
        // but the LimitRange must exist before any pod is admitted). Ignore AlreadyExists.
        await clusterAccess.EnsureNamespaceAsync(ns, ct);

        // Containers that set their own requests/limits keep them; this only fills the gaps.
        string limitRange = $$"""
            apiVersion: v1
            kind: LimitRange
            metadata:
              name: entkube-defaults
              namespace: {{ns}}
            spec:
              limits:
                - type: Container
                  defaultRequest:
                    cpu: 50m
                    memory: 128Mi
                  default:
                    cpu: "1"
                    memory: 1Gi
            """;

        await clusterAccess.ApplyManifestAsync(limitRange, ct);
    }

    /// <summary>
    /// Extracts the full chart from a Helm release secret stored on the cluster.
    /// Helm stores the chart (metadata, templates, default values) inside the release
    /// data, so we can reconstruct a local chart directory without needing the repo URL.
    /// Returns the path to a temp chart directory, or null if extraction failed.
    /// </summary>
    private static async Task<string?> ExtractChartFromReleaseAsync(
        EntKube.Web.Services.Clusters.IClusterClient clusterAccess, string releaseName, string? ns,
        CancellationToken ct)
    {
        try
        {
            using Kubernetes client = clusterAccess.CreateSdkClient();

            // Helm stores releases as secrets with label owner=helm, name=<release>.
            // The latest revision is the one with the highest version number.

            string targetNs = ns ?? "default";
            V1SecretList secrets = await client.ListNamespacedSecretAsync(
                targetNs,
                labelSelector: $"owner=helm,name={releaseName}",
                cancellationToken: ct);

            if (secrets.Items.Count == 0)
            {
                return null;
            }

            // Find the latest revision by sorting on the "version" label.

            V1Secret latest = secrets.Items
                .OrderByDescending(s =>
                    s.Metadata.Labels.TryGetValue("version", out string? v) && int.TryParse(v, out int ver) ? ver : 0)
                .First();

            if (latest.Data is null || !latest.Data.TryGetValue("release", out byte[]? rawData) || rawData is null)
            {
                return null;
            }

            // Decode: UTF-8 → base64 → gzip → JSON (same format as ComponentScanService).

            string helmBase64 = Encoding.UTF8.GetString(rawData);
            byte[] gzipped = Convert.FromBase64String(helmBase64);

            using MemoryStream compressedStream = new(gzipped);
            using GZipStream gzipStream = new(compressedStream, CompressionMode.Decompress);
            using MemoryStream decompressedStream = new();
            await gzipStream.CopyToAsync(decompressedStream, ct);
            byte[] jsonBytes = decompressedStream.ToArray();

            using JsonDocument doc = JsonDocument.Parse(jsonBytes);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("chart", out JsonElement chart))
            {
                return null;
            }

            // Create a temp chart directory and write Chart.yaml + templates.

            string chartDir = Path.Combine(Path.GetTempPath(), $"entkube-chart-{Guid.NewGuid()}");
            Directory.CreateDirectory(chartDir);

            // Write Chart.yaml from metadata.

            if (chart.TryGetProperty("metadata", out JsonElement metadata))
            {
                StringBuilder chartYaml = new();
                chartYaml.AppendLine($"apiVersion: v2");

                if (metadata.TryGetProperty("name", out JsonElement name))
                {
                    chartYaml.AppendLine($"name: {name.GetString()}");
                }

                if (metadata.TryGetProperty("version", out JsonElement version))
                {
                    chartYaml.AppendLine($"version: {version.GetString()}");
                }

                if (metadata.TryGetProperty("appVersion", out JsonElement appVersion))
                {
                    chartYaml.AppendLine($"appVersion: \"{appVersion.GetString()}\"");
                }

                if (metadata.TryGetProperty("description", out JsonElement desc))
                {
                    chartYaml.AppendLine($"description: {desc.GetString()}");
                }

                if (metadata.TryGetProperty("type", out JsonElement type))
                {
                    chartYaml.AppendLine($"type: {type.GetString()}");
                }

                await File.WriteAllTextAsync(
                    Path.Combine(chartDir, "Chart.yaml"), chartYaml.ToString(), ct);
            }

            // Write default values.yaml.

            if (chart.TryGetProperty("values", out JsonElement values))
            {
                await File.WriteAllTextAsync(
                    Path.Combine(chartDir, "values.yaml"), values.GetRawText(), ct);
            }

            // Write templates.

            if (chart.TryGetProperty("templates", out JsonElement templates)
                && templates.ValueKind == JsonValueKind.Array)
            {
                string templatesDir = Path.Combine(chartDir, "templates");
                Directory.CreateDirectory(templatesDir);

                foreach (JsonElement tmpl in templates.EnumerateArray())
                {
                    string? tmplName = tmpl.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                    string? tmplData = tmpl.TryGetProperty("data", out JsonElement d) ? d.GetString() : null;

                    if (tmplName is null || tmplData is null)
                    {
                        continue;
                    }

                    // Template data is base64-encoded.

                    byte[] tmplBytes = Convert.FromBase64String(tmplData);
                    string tmplPath = Path.Combine(templatesDir, tmplName.Replace("templates/", ""));
                    string? tmplDir = Path.GetDirectoryName(tmplPath);

                    if (tmplDir is not null)
                    {
                        Directory.CreateDirectory(tmplDir);
                    }

                    await File.WriteAllBytesAsync(tmplPath, tmplBytes, ct);
                }
            }

            // Write CRDs if present.

            if (chart.TryGetProperty("files", out JsonElement files)
                && files.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement file in files.EnumerateArray())
                {
                    string? fileName = file.TryGetProperty("name", out JsonElement fn) ? fn.GetString() : null;
                    string? fileData = file.TryGetProperty("data", out JsonElement fd) ? fd.GetString() : null;

                    if (fileName is null || fileData is null)
                    {
                        continue;
                    }

                    byte[] fileBytes = Convert.FromBase64String(fileData);
                    string filePath = Path.Combine(chartDir, fileName);
                    string? fileDir = Path.GetDirectoryName(filePath);

                    if (fileDir is not null)
                    {
                        Directory.CreateDirectory(fileDir);
                    }

                    await File.WriteAllBytesAsync(filePath, fileBytes, ct);
                }
            }

            return chartDir;
        }
        catch
        {
            // If extraction fails for any reason, return null so the caller
            // proceeds with the bare chart name (which will likely fail with
            // a clear Helm error message).
            return null;
        }
    }

    /// <summary>
    /// Returns the names of all cert-manager ClusterIssuer resources on the cluster.
    /// Used to populate ClusterIssuer selector dropdowns in the UI.
    /// Returns an empty list if kubectl fails or cert-manager is not installed.
    /// </summary>
    /// <param name="tenantId">
    /// Whose cluster this must be. It was not asked for, and the lookup had no tenant predicate,
    /// so any cluster id in the installation listed its issuers — a read rather than a write, but
    /// a ClusterIssuer name is a piece of another tenant's configuration. Every one of the four
    /// callers is a page that already holds a tenant.
    /// </param>
    public async Task<List<string>> ListClusterIssuersAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        EntKube.Web.Services.Clusters.IClusterClient? clusterAccess =
            await clusterClients.ForAsync(tenantId, clusterId, ct);

        if (clusterAccess is null)
            return [];

        try
        {
            // Cluster-scoped, so no namespace. An empty answer and an unreachable cluster are the
            // same thing to the caller — a picker with nothing in it — which is what the catch
            // preserves: this populates a dropdown, and throwing would take the page down with it.
            string json = await clusterAccess.GetJsonAsync("clusterissuers.cert-manager.io", "", ct: ct);

            return string.IsNullOrWhiteSpace(json) ? [] : ParseJsonResourceNames(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private static List<string> ParseJsonResourceNames(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out JsonElement items))
                return [];

            return items.EnumerateArray()
                .Select(item => item.GetProperty("metadata").GetProperty("name").GetString() ?? "")
                .Where(n => !string.IsNullOrEmpty(n))
                .OrderBy(n => n)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Runs a CLI process (helm or kubectl) and captures its output.
    /// </summary>
    /// <summary>
    /// Reads a Service's ports with kubectl, for deciding how the Istio gateway should connect to
    /// each of them. Returns an empty list when the service can't be read or parsed — callers must
    /// read that as "nothing known about the ports", never as "no TLS ports".
    /// </summary>
    private static async Task<List<KubeServicePort>> GetServicePortsAsync(
        EntKube.Web.Services.Clusters.IClusterClient clusterAccess, string ns, string serviceName,
        CancellationToken ct)
    {
        string json;
        try
        {
            json = await clusterAccess.GetJsonAsync($"svc/{serviceName}", ns, ct: ct);
        }
        catch
        {
            // A service that cannot be read is "nothing known about the ports" — the summary above
            // is explicit that callers must not read it as "no TLS ports".
            return [];
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        HelmExecutionResult result = new() { Success = true, Output = json };

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(result.Output);
            if (!doc.RootElement.TryGetProperty("spec", out System.Text.Json.JsonElement spec)
                || !spec.TryGetProperty("ports", out System.Text.Json.JsonElement ports)
                || ports.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return [];
            }

            List<KubeServicePort> parsed = [];
            foreach (System.Text.Json.JsonElement port in ports.EnumerateArray())
            {
                if (!port.TryGetProperty("port", out System.Text.Json.JsonElement number)
                    || !number.TryGetInt32(out int portNumber))
                {
                    continue;
                }

                parsed.Add(new KubeServicePort(
                    port.TryGetProperty("name", out System.Text.Json.JsonElement name) ? name.GetString() : null,
                    portNumber,
                    port.TryGetProperty("protocol", out System.Text.Json.JsonElement proto) ? proto.GetString() ?? "TCP" : "TCP",
                    port.TryGetProperty("appProtocol", out System.Text.Json.JsonElement app) ? app.GetString() : null));
            }

            return parsed;
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <param name="stdin">Written to the process's standard input and then closed. Used for secrets —
    /// a password in <paramref name="arguments"/> is readable by any process on the host and lands in
    /// logs, so anything sensitive comes through here instead.</param>
    /// <summary>
    /// True when a helm failure is the <c>--wait</c> deadline running out rather than a real error.
    /// Helm has worded this two ways across versions — the older "timed out waiting for the condition"
    /// and the current, far less helpful "context deadline exceeded" — so both are recognised.
    /// </summary>
    public static bool LooksLikeWaitTimeout(string? helmOutput) =>
        helmOutput is not null
        && (helmOutput.Contains("context deadline exceeded", StringComparison.OrdinalIgnoreCase)
            || helmOutput.Contains("timed out waiting for the condition", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Asks the cluster what was still not ready when helm gave up, and renders it as a few lines an
    /// operator can act on. Best-effort throughout: a diagnosis that fails must not replace or obscure
    /// helm's own error, so anything unexpected here simply yields nothing.
    /// </summary>
    /// <summary>
    /// One <c>-o json</c> read, or null when the cluster will not answer.
    ///
    /// <para>The seam raises on a failed read, and the callers here treated a non-zero exit as
    /// "no data" — so the exception is turned back into the null they were already written for.
    /// Swallowing it is correct only because this is a diagnostic path: the alternative is an
    /// install failure report that fails to be produced.</para>
    /// </summary>
    private static async Task<string?> ReadJsonOrNullAsync(
        EntKube.Web.Services.Clusters.IClusterClient clusterAccess, string resource, string ns,
        CancellationToken ct)
    {
        try
        {
            string json = await clusterAccess.GetJsonAsync(resource, ns, ct: ct);
            return string.IsNullOrWhiteSpace(json) ? null : json;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string> DescribeStalledWorkloadsAsync(
        string ns, EntKube.Web.Services.Clusters.IClusterClient clusterAccess,
        CancellationToken ct)
    {
        try
        {
            // Through the seam. Both reads stay best-effort in exactly the way they were: this
            // whole method exists to explain a stalled install, so a read that fails must leave
            // the explanation thinner rather than replace it with an error.
            string? podsJson = await ReadJsonOrNullAsync(clusterAccess, "pods", ns, ct);
            string? claimsJson = await ReadJsonOrNullAsync(clusterAccess, "pvc", ns, ct);

            string summary = SummarizeStalledWorkloads(ns, podsJson, claimsJson);

            if (summary.Length == 0) return "";

            // A container that is running and simply never reports ready has no status text to explain
            // itself — "not ready" is the whole of what the API says. What it is waiting for is in its
            // log, and only at the END of it: these images print a screenful of registration banners at
            // startup, so the head of the log looks identical whether the thing came up or hung. Fetching
            // the tail here is what turns the report into the answer instead of a place to start looking.
            List<string> tails = [];

            foreach ((string pod, string container) in FindSilentlyUnreadyContainers(podsJson))
            {
                // Through the seam, which takes a container now. That parameter is the whole
                // reason this method used to need a kubeconfig on disk: the log tail of ONE
                // container of a stalled multi-container pod is what explains the stall, and
                // GetPodLogsAsync could not ask for it.
                string log;
                try
                {
                    log = await clusterAccess.GetPodLogsAsync(
                        pod, ns, LogTailLines, container, ct);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not read the log tail of {Pod}/{Container}.", pod, container);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(log))
                {
                    tails.Add($"Last {LogTailLines} log lines from {pod} ({container}):\n{log.TrimEnd()}");
                }
            }

            return tails.Count == 0 ? summary : $"{summary}\n\n{string.Join("\n\n", tails)}";
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not collect stalled-workload diagnostics for namespace {Namespace}.", ns);
            return "";
        }
    }

    /// <summary>How much of a stalled container's log to quote. Enough to show a retry loop, not a novel.</summary>
    private const int LogTailLines = 12;

    /// <summary>At most this many containers are quoted, so one broken chart cannot flood the output.</summary>
    private const int MaxQuotedContainers = 3;

    /// <summary>
    /// The containers worth quoting a log from: running, not ready, and saying nothing about why through
    /// the API. A container that is waiting or terminated already carries its reason — ImagePullBackOff,
    /// CrashLoopBackOff and the crash message are all in the pod status — and quoting those adds noise.
    /// This is the other case, the silent one, where the process is up and blocked on something it is
    /// only telling its own log about.
    /// </summary>
    public static List<(string Pod, string Container)> FindSilentlyUnreadyContainers(string? podsJson)
    {
        List<(string, string)> found = [];

        foreach (JsonElement pod in EnumerateItems(podsJson))
        {
            if (found.Count >= MaxQuotedContainers) break;

            string? name = Text(pod, "metadata", "name");
            if (name is null || Text(pod, "status", "phase") != "Running") continue;

            if (!pod.TryGetProperty("status", out JsonElement status)
                || !status.TryGetProperty("containerStatuses", out JsonElement containers)
                || containers.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement c in containers.EnumerateArray())
            {
                bool ready = c.TryGetProperty("ready", out JsonElement r) && r.ValueKind == JsonValueKind.True;
                bool running = c.TryGetProperty("state", out JsonElement st)
                    && st.ValueKind == JsonValueKind.Object
                    && st.TryGetProperty("running", out _);

                if (ready || !running) continue;

                string? container = c.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                if (container is not null)
                {
                    found.Add((name, container));
                    break;   // one container per pod is enough to explain it
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Turns <c>kubectl get pods/pvc -o json</c> into the short list of things that were not ready.
    ///
    /// <para>Only the unready are listed. A timed-out install of a large chart usually has one or two
    /// real problems among a dozen healthy pods, and printing the healthy ones buries the answer.</para>
    /// </summary>
    public static string SummarizeStalledWorkloads(string ns, string? podsJson, string? pvcJson)
    {
        List<string> lines = [];

        foreach (JsonElement pod in EnumerateItems(podsJson))
        {
            string name = Text(pod, "metadata", "name") ?? "(unnamed)";
            string phase = Text(pod, "status", "phase") ?? "Unknown";

            if (phase is "Succeeded") continue;

            string? detail = DescribeUnreadyPod(pod, phase);
            if (detail is not null)
            {
                lines.Add($"  pod/{name} — {detail}");
            }
        }

        foreach (JsonElement pvc in EnumerateItems(pvcJson))
        {
            string name = Text(pvc, "metadata", "name") ?? "(unnamed)";
            string phase = Text(pvc, "status", "phase") ?? "Unknown";

            if (phase != "Bound")
            {
                lines.Add($"  persistentvolumeclaim/{name} — {phase} (no volume was provisioned; "
                    + "check the StorageClass)");
            }
        }

        if (lines.Count == 0) return "";

        return $"Helm stopped waiting. Still not ready in namespace '{ns}':\n"
            + string.Join("\n", lines)
            + "\n\nThe release is left installed but failed; fix the cause and apply again.";
    }

    /// <summary>
    /// Why one pod is not ready, or null when it is. Reads the container statuses first because they
    /// carry the actionable text (ImagePullBackOff, CrashLoopBackOff and the crash message), and falls
    /// back to the scheduling condition, which is what explains a pod that never got a node at all.
    /// </summary>
    private static string? DescribeUnreadyPod(JsonElement pod, string phase)
    {
        if (pod.TryGetProperty("status", out JsonElement status)
            && status.TryGetProperty("containerStatuses", out JsonElement containers)
            && containers.ValueKind == JsonValueKind.Array)
        {
            List<string> unready = [];

            foreach (JsonElement c in containers.EnumerateArray())
            {
                bool ready = c.TryGetProperty("ready", out JsonElement r) && r.ValueKind == JsonValueKind.True;
                if (ready) continue;

                string cname = c.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "?" : "?";
                string? reason =
                    Text(c, "state", "waiting", "reason")
                    ?? Text(c, "state", "terminated", "reason")
                    ?? "not ready";
                string? message = Text(c, "state", "waiting", "message") ?? Text(c, "state", "terminated", "message");

                int restarts = c.TryGetProperty("restartCount", out JsonElement rc) && rc.TryGetInt32(out int rcv) ? rcv : 0;
                string restartNote = restarts > 0 ? $", {restarts} restarts" : "";

                unready.Add(message is null
                    ? $"container '{cname}': {reason}{restartNote}"
                    : $"container '{cname}': {reason}{restartNote} — {Collapse(message)}");
            }

            if (unready.Count > 0)
            {
                return $"{phase}, {string.Join("; ", unready)}";
            }

            // Every container is ready and the pod is Running: not what helm was waiting on.
            if (phase == "Running") return null;
        }

        // No container statuses at all means it was never scheduled — the condition says why.
        if (pod.TryGetProperty("status", out JsonElement st)
            && st.TryGetProperty("conditions", out JsonElement conds)
            && conds.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement cond in conds.EnumerateArray())
            {
                string? type = cond.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                string? state = cond.TryGetProperty("status", out JsonElement sv) ? sv.GetString() : null;

                if (type == "PodScheduled" && state == "False")
                {
                    string? msg = cond.TryGetProperty("message", out JsonElement m) ? m.GetString() : null;
                    string? reason = cond.TryGetProperty("reason", out JsonElement rs) ? rs.GetString() : null;
                    return $"{phase} — {reason ?? "not scheduled"}{(msg is null ? "" : $": {Collapse(msg)}")}";
                }
            }
        }

        return phase == "Running" ? null : phase;
    }

    private static IEnumerable<JsonElement> EnumerateItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) yield break;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            yield break;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("items", out JsonElement items)
                || items.ValueKind != JsonValueKind.Array)
            {
                yield break;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                yield return item.Clone();
            }
        }
    }

    /// <summary>Reads a nested string property, or null when any step of the path is absent.</summary>
    private static string? Text(JsonElement element, params string[] path)
    {
        JsonElement current = element;

        foreach (string segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object
                || !current.TryGetProperty(segment, out JsonElement next))
            {
                return null;
            }
            current = next;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    /// <summary>Folds a multi-line kubelet message onto one line and caps it, so the list stays readable.</summary>
    private static string Collapse(string message)
    {
        string flat = string.Join(" ", message.Split('\n', StringSplitOptions.RemoveEmptyEntries |
                                                          StringSplitOptions.TrimEntries));
        return flat.Length <= 300 ? flat : flat[..300] + "…";
    }

    private static async Task<HelmExecutionResult> RunProcessAsync(
        string program, string arguments, CancellationToken ct, string? stdin = null)
    {
        ProcessStartInfo psi = new()
        {
            FileName = program,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.EnvironmentVariables["HOME"] = "/tmp";

        using Process process = new() { StartInfo = psi };

        try
        {
            process.Start();

            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin);
                process.StandardInput.Close();
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            // Always combine stdout and stderr so errors aren't silently dropped.
            // helm prints informational messages (e.g. "Installing it now.") to stdout
            // and errors (timeouts, render failures) to stderr. If we only show stdout,
            // the real failure reason is invisible.
            string combined = (stdout.Trim() + (string.IsNullOrWhiteSpace(stderr) ? "" : "\n" + stderr.Trim())).Trim();

            return new HelmExecutionResult
            {
                Success = process.ExitCode == 0,
                ExitCode = process.ExitCode,
                Output = combined
            };
        }
        catch (Exception ex)
        {
            return new HelmExecutionResult
            {
                Success = false,
                Output = HelmExecutionResult.DescribeLaunchFailure(program, ex)
            };
        }
    }

    /// <summary>
    /// Corrects the ServiceName on a route so it matches the actual Kubernetes Service
    /// created by the Helm chart, which may differ from the bare release name.
    ///
    /// keycloakx: Helm creates "{releaseName}-keycloakx", not "{releaseName}".
    /// Older routes stored just the release name — this fixes them at apply time.
    /// </summary>
    private static void FixRouteServiceName(ExternalRoute route, ClusterComponent comp)
    {
        string releaseName = comp.ReleaseName ?? comp.Name;

        if (comp.HelmChartName == "keycloakx")
        {
            // keycloakx chart creates two services: {rel}-keycloakx-headless (headless/StatefulSet)
            // and {rel}-keycloakx-http (ClusterIP with ports 80/8443/9000). Route to the latter.
            string expected = $"{releaseName}-keycloakx-http";

            if (!string.Equals(route.ServiceName, expected, StringComparison.OrdinalIgnoreCase))
                route.ServiceName = expected;

            return;
        }

        // A component whose hostname is split across several Services (Harbor) used to have its route
        // pointed at the chart's bundled proxy, named after the release. EntKube no longer installs
        // that proxy — it does the split itself — so the stored name is a Service that is about to
        // stop existing. The rules come from the catalog either way; this keeps what the UI shows,
        // and what a DestinationRule is built for, pointing at something real.
        if (ExternalRouteService.PrimaryBackendService(comp.Name, comp.HelmChartName, releaseName)
            is string primary
            && !string.Equals(route.ServiceName, primary, StringComparison.OrdinalIgnoreCase))
        {
            route.ServiceName = primary;
        }
    }
}

/// <summary>
/// Result of executing a Helm CLI command against a cluster.
/// </summary>
public class HelmExecutionResult
{
    public bool Success { get; set; }
    public int ExitCode { get; set; }
    public string Output { get; set; } = "";

    /// <summary>
    /// Explains why an external CLI could not be launched.
    ///
    /// A missing binary surfaces as a bare ENOENT whose message names the working directory and
    /// not the executable ("...with working directory '/app'. No such file or directory"), which
    /// reads as a path problem inside the app rather than a tool absent from the image. Saying so
    /// outright turns it into something an operator can act on.
    /// </summary>
    public static string DescribeLaunchFailure(string program, Exception ex)
    {
        bool notFound = ex is System.ComponentModel.Win32Exception { NativeErrorCode: 2 };

        return notFound
            ? $"'{program}' is not installed in the EntKube container image, so this operation "
              + $"cannot run. Rebuild or update the image, then verify with: "
              + $"docker run --rm --entrypoint {program} <image> version"
            : $"Failed to run {program}: {ex.Message}";
    }
}
