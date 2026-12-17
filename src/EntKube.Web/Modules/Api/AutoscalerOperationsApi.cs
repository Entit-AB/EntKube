using EntKube.Contracts.Delivery;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Delivery's implementation of <see cref="IAutoscalerOperations"/>: the Autoscaling tab's autoscalers,
/// for a caller that has no page.
///
/// <para>The story: an agent asks to scale an app's worker on queue length. First we make sure the
/// app and the environment are both the tenant's, and that any autoscaler it names is that app's, in
/// that environment — every other answer is "not found". Then we check what the service would refuse
/// as a conflict (a name taken, a workload another autoscaler already drives) so that it is answered
/// as one, and let <see cref="KedaScalerService"/> refuse the rest as a bad request.</para>
/// </summary>
public sealed class AutoscalerOperationsApi(
    IDbContextFactory<DeliveryDbContext> dbFactory,
    KedaScalerService scalers) : IAutoscalerOperations
{
    public async Task<AutoscalerList?> ListAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await PairIsTenantsAsync(tenantId, appId, environmentId, ct))
        {
            return null;
        }

        List<KedaScaler> stored = await scalers.GetScalersAsync(tenantId, appId, environmentId, ct);
        bool installed = await scalers.IsKedaAvailableAsync(tenantId, environmentId, ct);

        return new AutoscalerList(installed, [.. stored.Select(View)]);
    }

    public async Task<AutoscalerScan?> ScanAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await PairIsTenantsAsync(tenantId, appId, environmentId, ct))
        {
            return null;
        }

        // Read-only. A namespace that could not be read is an error in the answer, and then nothing
        // is called "not applied": unreadable is not empty.
        AutoscalerScanResult scan = await scalers.ScanEnvironmentAsync(tenantId, appId, environmentId, ct);

        return new AutoscalerScan(
            scan.ScannedTargets,
            [.. scan.Live.Select(l => new LiveAutoscalerView(
                l.ClusterName, l.Namespace, l.Kind.ToString(), l.Name, l.TargetKind, l.TargetName,
                l.MinReplicas, l.MaxReplicas, l.CurrentReplicas, l.DesiredReplicas,
                l.Summary, l.StatusNote, l.Owner.ToString(), l.OwnerName, l.Conflict))],
            scan.Errors,
            scan.NotApplied);
    }

    public Task<AutoscalerChange> CreateAsync(
        Guid tenantId, Guid appId, Guid environmentId, AutoscalerRequest request, CancellationToken ct = default) =>
        SaveAsync(tenantId, appId, environmentId, null, request, ct);

    public Task<AutoscalerChange> UpdateAsync(
        Guid tenantId, Guid appId, Guid environmentId, Guid autoscalerId, AutoscalerRequest request, CancellationToken ct = default) =>
        SaveAsync(tenantId, appId, environmentId, autoscalerId, request, ct);

    public async Task<GovernanceOutcome> DeleteAsync(
        Guid tenantId, Guid appId, Guid environmentId, Guid autoscalerId, CancellationToken ct = default)
    {
        // Only the app's own, in this environment. The service deletes by id and tenant, so this is
        // where naming another app's autoscaler through this one is stopped.
        if (await FindOwnAsync(tenantId, appId, environmentId, autoscalerId, ct) is null)
        {
            return GovernanceOutcome.NotFound;
        }

        return await scalers.DeleteScalerAsync(tenantId, autoscalerId, ct) ? GovernanceOutcome.Done : GovernanceOutcome.NotFound;
    }

    public async Task<GovernanceApply?> ApplyAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await PairIsTenantsAsync(tenantId, appId, environmentId, ct))
        {
            return null;
        }

        List<(string Target, bool Success, string Output)> results =
            await scalers.ApplyToEnvironmentAsync(tenantId, appId, environmentId, ct);

        return new GovernanceApply([.. results.Select(r => new GovernanceApplyTarget(r.Target, r.Success, r.Output))]);
    }

    /// <summary>
    /// Creates an autoscaler (<paramref name="id"/> null) or changes one, and answers with how it was
    /// and how it is.
    /// </summary>
    private async Task<AutoscalerChange> SaveAsync(
        Guid tenantId, Guid appId, Guid environmentId, Guid? id, AutoscalerRequest request, CancellationToken ct)
    {
        // Whose app, whose environment, and — for a change — whose autoscaler.
        if (!await PairIsTenantsAsync(tenantId, appId, environmentId, ct))
        {
            return new AutoscalerChange(GovernanceOutcome.NotFound, null, null, null);
        }

        KedaScaler? before = null;

        if (id is { } existingId)
        {
            before = await FindOwnAsync(tenantId, appId, environmentId, existingId, ct);

            if (before is null)
            {
                return new AutoscalerChange(GovernanceOutcome.NotFound, null, null, null);
            }
        }

        // Which kind: the three the tab offers.
        KedaScalerKind? kind = ParseKind(request.Kind);

        if (kind is null)
        {
            return Invalid("Kind is ScaledObject (KEDA), Hpa (a HorizontalPodAutoscaler on CPU or memory) or Custom (YAML).");
        }

        // The clashes are answered as clashes: a name the app already uses here, or a workload another
        // of its autoscalers already drives — two on one workload overwrite each other's replica count.
        string name = (request.Name ?? "").Trim().ToLowerInvariant();
        List<KedaScaler> existing = await scalers.GetScalersAsync(tenantId, appId, environmentId, ct);

        if (name.Length > 0 && existing.Any(s => s.Name == name && s.Id != id))
        {
            return new AutoscalerChange(GovernanceOutcome.Refused,
                $"This app already has an autoscaler named '{name}' in this environment.", null, null);
        }

        KedaScaler candidate = new()
        {
            Id = id ?? Guid.Empty,
            Name = name,
            Kind = kind.Value,
            ScaleTargetKind = string.IsNullOrWhiteSpace(request.TargetKind) ? "Deployment" : request.TargetKind.Trim(),
            ScaleTargetName = request.TargetName?.Trim(),
        };

        if (KedaScalerService.FindTargetConflict(existing, candidate) is { } conflict)
        {
            return new AutoscalerChange(GovernanceOutcome.Refused, conflict, null, null);
        }

        // Everything else the service checks, and refuses with the reason: an HPA with no metric, a
        // ScaledObject with no trigger, a minimum of zero where only KEDA can scale to zero.
        KedaScaler after;

        try
        {
            after = kind.Value switch
            {
                KedaScalerKind.ScaledObject => await scalers.SaveScaledObjectAsync(
                    tenantId, appId, environmentId, id, name, candidate.ScaleTargetKind, request.TargetName ?? "",
                    request.MinReplicas, request.MaxReplicas, request.PollingInterval, request.CooldownPeriod,
                    request.Triggers ?? "", ct),
                KedaScalerKind.Hpa => await scalers.SaveHpaAsync(
                    tenantId, appId, environmentId, id, name, candidate.ScaleTargetKind, request.TargetName ?? "",
                    request.MinReplicas, request.MaxReplicas, request.TargetCpuUtilization, request.TargetMemoryUtilization,
                    request.Behavior, ct),
                _ => await scalers.SaveCustomAsync(tenantId, appId, environmentId, id, name, request.Yaml ?? "", ct),
            };
        }
        catch (InvalidOperationException refused)
        {
            return Invalid(refused.Message);
        }

        return new AutoscalerChange(GovernanceOutcome.Done, null, before is null ? null : View(before), View(after));
    }

    private async Task<bool> PairIsTenantsAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Apps.AnyAsync(a => a.Id == appId && a.Customer.TenantId == tenantId, ct)
            && await db.Environments.AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);
    }

    private async Task<KedaScaler?> FindOwnAsync(
        Guid tenantId, Guid appId, Guid environmentId, Guid autoscalerId, CancellationToken ct)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.KedaScalers.AsNoTracking().FirstOrDefaultAsync(s =>
            s.Id == autoscalerId && s.TenantId == tenantId && s.AppId == appId && s.EnvironmentId == environmentId, ct);
    }

    private static KedaScalerKind? ParseKind(string? kind) =>
        Enum.GetNames<KedaScalerKind>().FirstOrDefault(n => string.Equals(n, kind?.Trim(), StringComparison.OrdinalIgnoreCase))
            is { } known
            ? Enum.Parse<KedaScalerKind>(known)
            : null;

    private static AutoscalerChange Invalid(string why) => new(GovernanceOutcome.Invalid, why, null, null);

    private static AutoscalerView View(KedaScaler s) => new(
        s.Id, s.Name, s.Kind.ToString(),
        s.Kind == KedaScalerKind.Custom ? null : s.ScaleTargetKind,
        s.Kind == KedaScalerKind.Custom ? null : s.ScaleTargetName,
        s.MinReplicaCount, s.MaxReplicaCount, s.PollingInterval, s.CooldownPeriod, s.TriggersYaml,
        s.TargetCpuUtilization, s.TargetMemoryUtilization, s.BehaviorYaml, s.CustomYaml, s.UpdatedAt);
}
