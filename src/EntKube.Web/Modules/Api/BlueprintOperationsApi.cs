using EntKube.Contracts.Fleet;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Fleet's implementation of <see cref="IBlueprintOperations"/>: the Blueprints page's actions for a
/// caller that is not on the page, through the same <see cref="ClusterBlueprintService"/>.
///
/// <para>⚠️ The service answers a missing row the way LINQ does — <c>FirstAsync</c> throws an
/// <see cref="InvalidOperationException"/> — and a refusal the same way, with a sentence. So every
/// method here finds what it was named first, through its parent and the tenant, and only then
/// calls the service; an exception after that is a refusal and its message is the reason. Left to
/// the service, "not this tenant's" would come back as a 409 saying "Sequence contains no
/// elements".</para>
/// </summary>
public sealed class BlueprintOperationsApi(
    IDbContextFactory<FleetDbContext> dbFactory,
    ClusterBlueprintService blueprints,
    BlueprintFromClusterService capture) : IBlueprintOperations
{
    /// <summary>The data services a service step can create: what the runner knows how to run.</summary>
    private static readonly string[] ServiceKinds = ["cnpg", "redis", "rabbitmq"];

    // ── Reading ──

    public async Task<IReadOnlyList<BlueprintSummary>> ListAsync(Guid tenantId, CancellationToken ct)
    {
        List<ClusterBlueprint> list = await blueprints.GetBlueprintsAsync(tenantId, ct);

        return [.. list.Select(b => new BlueprintSummary(b.Id, b.Name, b.Description, ProvisionsItsCluster(b), b.CreatedAt))];
    }

    public async Task<BlueprintView?> GetAsync(Guid tenantId, Guid blueprintId, CancellationToken ct)
    {
        // The blueprint with its steps comes from the service, its variables with their values per
        // environment from a second read; both are confined to the tenant by the service itself.
        ClusterBlueprint? blueprint = await blueprints.GetBlueprintAsync(tenantId, blueprintId, ct);

        if (blueprint is null)
        {
            return null;
        }

        List<BlueprintVariable> variables = await blueprints.GetVariablesAsync(tenantId, blueprintId, ct);
        return View(blueprint, variables);
    }

    public async Task<BlueprintPreview?> PreviewAsync(Guid tenantId, Guid blueprintId, Guid clusterId, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct) || !await ClusterIsTheirsAsync(tenantId, clusterId, ct))
        {
            return null;
        }

        ClusterBlueprintService.VariablesPreviewResult preview =
            await blueprints.PreviewVariablesAsync(tenantId, clusterId, blueprintId, ct);

        return new BlueprintPreview(
            [.. preview.Variables.Select(v => new BlueprintPreviewVariable(v.Name, v.Value, v.Resolved))],
            preview.UnresolvedReferences);
    }

    // ── Bringing blueprints into being, and removing them ──

    public async Task<BlueprintChange> CreateAsync(Guid tenantId, string name, string? description, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return BlueprintChange.Invalid("A blueprint needs a name.");
        }

        // The service refuses a name the tenant already uses, with a sentence that says so.
        try
        {
            ClusterBlueprint created = await blueprints.CreateBlueprintAsync(tenantId, name.Trim(), description, ct);
            return await ChangedAsync(tenantId, created.Id, ct);
        }
        catch (InvalidOperationException ex)
        {
            return BlueprintChange.Refused(ex.Message);
        }
    }

    public async Task<BlueprintChange> RenameAsync(
        Guid tenantId, Guid blueprintId, string name, string? description, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct))
        {
            return BlueprintChange.NotFound();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return BlueprintChange.Invalid("A blueprint needs a name.");
        }

        // Creating a blueprint refuses a taken name; renaming one into it never did, and two
        // blueprints with one name cannot be told apart on the page. So the rename asks first.
        string tidy = name.Trim();

        await using (FleetDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            bool taken = await db.ClusterBlueprints.AnyAsync(
                b => b.TenantId == tenantId && b.Name == tidy && b.Id != blueprintId, ct);

            if (taken)
            {
                return BlueprintChange.Refused($"A blueprint named '{tidy}' already exists.");
            }
        }

        await blueprints.UpdateBlueprintAsync(tenantId, blueprintId, tidy, description, ct);
        return await ChangedAsync(tenantId, blueprintId, ct);
    }

    public async Task<BlueprintOutcome> DeleteAsync(Guid tenantId, Guid blueprintId, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct))
        {
            return BlueprintOutcome.NotFound;
        }

        await blueprints.DeleteBlueprintAsync(tenantId, blueprintId, ct);
        return BlueprintOutcome.Done;
    }

    public async Task<BlueprintCapture> CaptureClusterAsync(
        Guid tenantId, Guid clusterId, string name, string? description, CancellationToken ct)
    {
        if (!await ClusterIsTheirsAsync(tenantId, clusterId, ct))
        {
            return BlueprintCapture.NotFound();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return BlueprintCapture.Invalid("A blueprint needs a name.");
        }

        // The capture reads the cluster's components and data services and writes them as steps,
        // turning environment-specific values into variables. A taken name is refused by the
        // blueprint it starts by creating.
        try
        {
            BlueprintFromClusterService.GenerateResult result =
                await capture.GenerateAsync(tenantId, clusterId, name.Trim(), description, ct);

            BlueprintView view = (await GetAsync(tenantId, result.Blueprint.Id, ct))!;
            return new BlueprintCapture(
                BlueprintOutcome.Done, null, view,
                result.ComponentSteps, result.ServiceSteps, result.VariablesCreated, result.Skipped);
        }
        catch (InvalidOperationException ex)
        {
            return BlueprintCapture.Refused(ex.Message);
        }
    }

    // ── Steps ──

    public async Task<BlueprintChange> AddStepAsync(
        Guid tenantId, Guid blueprintId, BlueprintStepRequest step, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct))
        {
            return BlueprintChange.NotFound();
        }

        // A component step starts where the page's form starts — the catalog's release name and
        // namespace and every field's default — and what was sent is laid over that.
        if (string.Equals(step.Type, "component", StringComparison.OrdinalIgnoreCase))
        {
            CatalogEntry? entry = ComponentCatalog.GetByKey(step.Key ?? "");

            if (entry is null || entry.Retired)
            {
                return BlueprintChange.Invalid(
                    $"'{step.Key}' is not in the component catalog. ListCatalog gives the keys a component step can use.");
            }

            if (UnknownParameter(entry, step.Parameters) is string unknown)
            {
                return BlueprintChange.Invalid(
                    $"'{unknown}' is not one of {entry.Key}'s form fields: {string.Join(", ", entry.FormFields.Select(f => f.Key))}.");
            }

            Dictionary<string, string> parameters = [];

            foreach (ComponentFormField field in entry.FormFields.Where(f => f.DefaultValue is not null))
            {
                parameters[field.Key] = field.DefaultValue!;
            }

            foreach ((string key, string value) in step.Parameters ?? new Dictionary<string, string>())
            {
                parameters[key] = value;
            }

            await blueprints.AddStepAsync(
                tenantId, blueprintId, BlueprintStepType.Component, entry.Key,
                string.IsNullOrWhiteSpace(step.Name) ? entry.DefaultReleaseName ?? entry.Key : step.Name,
                string.IsNullOrWhiteSpace(step.Namespace) ? entry.DefaultNamespace : step.Namespace,
                parameters, ct);

            return await ChangedAsync(tenantId, blueprintId, ct);
        }

        // A service step creates a data service on the cluster. Only the kinds the runner knows can
        // run; anything else would fail every bootstrap at that step.
        if (string.Equals(step.Type, "service", StringComparison.OrdinalIgnoreCase))
        {
            string kind = (step.Key ?? "").Trim().ToLowerInvariant();

            if (!ServiceKinds.Contains(kind))
            {
                return BlueprintChange.Invalid(
                    $"'{step.Key}' is not a data service a blueprint can create; it can create {string.Join(", ", ServiceKinds)}.");
            }

            await blueprints.AddStepAsync(
                tenantId, blueprintId, BlueprintStepType.Service, kind,
                string.IsNullOrWhiteSpace(step.Name) ? kind : step.Name,
                string.IsNullOrWhiteSpace(step.Namespace) ? "default" : step.Namespace,
                step.Parameters, ct);

            return await ChangedAsync(tenantId, blueprintId, ct);
        }

        // Provisioning a cloud cluster is set up on the Blueprints page, with its credentials.
        return BlueprintChange.Invalid($"A step's type is 'component' or 'service', not '{step.Type}'.");
    }

    public async Task<BlueprintChange> ChangeStepAsync(
        Guid tenantId, Guid blueprintId, Guid stepId, BlueprintStepChangeRequest change, CancellationToken ct)
    {
        if (await FindStepAsync(tenantId, blueprintId, stepId, ct) is not BlueprintStep step)
        {
            return BlueprintChange.NotFound();
        }

        Dictionary<string, string> stored = ClusterBlueprintService.DeserializeParams(step.ParametersJson);
        Dictionary<string, string> parameters = stored;
        CatalogEntry? entry = step.StepType == BlueprintStepType.Component ? ComponentCatalog.GetByKey(step.Key) : null;

        if (change.Parameters is not null)
        {
            if (entry is not null && UnknownParameter(entry, change.Parameters) is string unknown)
            {
                return BlueprintChange.Invalid(
                    $"'{unknown}' is not one of {entry.Key}'s form fields: {string.Join(", ", entry.FormFields.Select(f => f.Key))}.");
            }

            // What was sent replaces the parameters — except a withheld one that was not sent. The
            // caller was never shown it, so leaving it out cannot mean "remove it".
            parameters = new Dictionary<string, string>(change.Parameters);

            foreach (string withheld in Withheld(step))
            {
                if (!parameters.ContainsKey(withheld) && stored.TryGetValue(withheld, out string? kept))
                {
                    parameters[withheld] = kept;
                }
            }
        }

        await blueprints.UpdateStepAsync(
            tenantId, stepId,
            string.IsNullOrWhiteSpace(change.Name) ? step.Name : change.Name,
            change.Namespace ?? step.Namespace,
            parameters, ct);

        return await ChangedAsync(tenantId, blueprintId, ct);
    }

    public async Task<BlueprintChange> MoveStepAsync(
        Guid tenantId, Guid blueprintId, Guid stepId, int direction, CancellationToken ct)
    {
        if (await FindStepAsync(tenantId, blueprintId, stepId, ct) is null)
        {
            return BlueprintChange.NotFound();
        }

        if (direction is not (-1 or 1))
        {
            return BlueprintChange.Invalid("A step moves one place: earlier (-1) or later (+1).");
        }

        await blueprints.MoveStepAsync(tenantId, stepId, direction, ct);
        return await ChangedAsync(tenantId, blueprintId, ct);
    }

    public async Task<BlueprintChange> RemoveStepAsync(Guid tenantId, Guid blueprintId, Guid stepId, CancellationToken ct)
    {
        if (await FindStepAsync(tenantId, blueprintId, stepId, ct) is null)
        {
            return BlueprintChange.NotFound();
        }

        await blueprints.DeleteStepAsync(tenantId, stepId, ct);
        return await ChangedAsync(tenantId, blueprintId, ct);
    }

    // ── Variables ──

    public async Task<BlueprintChange> AddVariableAsync(
        Guid tenantId, Guid blueprintId, string name, string? description, string? defaultValue, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct))
        {
            return BlueprintChange.NotFound();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return BlueprintChange.Invalid("A variable needs a name.");
        }

        // A taken name is the service's refusal, in its words.
        try
        {
            await blueprints.AddVariableAsync(tenantId, blueprintId, name, description, defaultValue, ct);
            return await ChangedAsync(tenantId, blueprintId, ct);
        }
        catch (InvalidOperationException ex)
        {
            return BlueprintChange.Refused(ex.Message);
        }
    }

    public async Task<BlueprintChange> ChangeVariableAsync(
        Guid tenantId, Guid blueprintId, Guid variableId, string name, string? description, string? defaultValue,
        CancellationToken ct)
    {
        if (!await VariableIsTheirsAsync(tenantId, blueprintId, variableId, ct))
        {
            return BlueprintChange.NotFound();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return BlueprintChange.Invalid("A variable needs a name.");
        }

        try
        {
            await blueprints.UpdateVariableAsync(tenantId, variableId, name, description, defaultValue, ct);
            return await ChangedAsync(tenantId, blueprintId, ct);
        }
        catch (InvalidOperationException ex)
        {
            return BlueprintChange.Refused(ex.Message);
        }
    }

    public async Task<BlueprintChange> RemoveVariableAsync(Guid tenantId, Guid blueprintId, Guid variableId, CancellationToken ct)
    {
        if (!await VariableIsTheirsAsync(tenantId, blueprintId, variableId, ct))
        {
            return BlueprintChange.NotFound();
        }

        await blueprints.DeleteVariableAsync(tenantId, variableId, ct);
        return await ChangedAsync(tenantId, blueprintId, ct);
    }

    public async Task<BlueprintChange> SetVariableValueAsync(
        Guid tenantId, Guid blueprintId, Guid variableId, Guid environmentId, string? value, CancellationToken ct)
    {
        // The variable through its blueprint, and the environment the tenant's own: a value written
        // against another tenant's environment would never be read, and saying so would tell the
        // caller that environment exists.
        if (!await VariableIsTheirsAsync(tenantId, blueprintId, variableId, ct))
        {
            return BlueprintChange.NotFound();
        }

        await using (FleetDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (!await db.Environments.AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct))
            {
                return BlueprintChange.NotFound();
            }
        }

        await blueprints.SetVariableValueAsync(tenantId, variableId, environmentId, value, ct);
        return await ChangedAsync(tenantId, blueprintId, ct);
    }

    // ── Runs ──

    public async Task<IReadOnlyList<BootstrapRunView>?> ListRunsAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        if (!await ClusterIsTheirsAsync(tenantId, clusterId, ct))
        {
            return null;
        }

        List<BootstrapRun> runs = await blueprints.GetRunsForClusterAsync(tenantId, clusterId, ct);
        return [.. runs.Select(r => RunView(r, withSteps: false))];
    }

    public async Task<BootstrapRunView?> GetRunAsync(Guid tenantId, Guid clusterId, Guid runId, CancellationToken ct)
    {
        // The run through its cluster: a run id named under a different cluster is not found.
        BootstrapRun? run = await blueprints.GetRunAsync(tenantId, runId, ct);
        return run is not null && run.ClusterId == clusterId ? RunView(run, withSteps: true) : null;
    }

    public async Task<BootstrapRunChange> BootstrapAsync(
        Guid tenantId, Guid clusterId, Guid blueprintId,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>>? overrides, string triggeredBy, CancellationToken ct)
    {
        if (!await ClusterIsTheirsAsync(tenantId, clusterId, ct))
        {
            return BootstrapRunChange.NotFound();
        }

        ClusterBlueprint? blueprint = await blueprints.GetBlueprintAsync(tenantId, blueprintId, ct);

        if (blueprint is null)
        {
            return BootstrapRunChange.NotFound();
        }

        // A blueprint that provisions its own cloud cluster puts that provisioning ahead of its steps
        // whenever the cluster is not yet provisioned — which, for a cluster that was registered
        // rather than provisioned, is always. Those are started from the Blueprints page.
        if (ProvisionsItsCluster(blueprint))
        {
            return BootstrapRunChange.Refused(
                "This blueprint provisions its own cloud cluster; it is started from the Blueprints page, not applied to a cluster that already exists.");
        }

        // An override names a step of this blueprint. One that does not is a mistake the run would
        // silently ignore.
        if (overrides?.Keys.FirstOrDefault(id => blueprint.Steps.All(s => s.Id != id)) is Guid stray && stray != Guid.Empty)
        {
            return BootstrapRunChange.Invalid($"Step {stray} is not a step of blueprint '{blueprint.Name}'.");
        }

        // The service snapshots the steps, resolves the variables for the cluster's environment, and
        // refuses an empty blueprint or a cluster that already has a run going.
        try
        {
            Dictionary<Guid, Dictionary<string, string>>? laid = overrides?.ToDictionary(
                o => o.Key, o => new Dictionary<string, string>(o.Value));

            BootstrapRun run = await blueprints.StartBootstrapAsync(tenantId, clusterId, blueprintId, laid, triggeredBy, ct);
            return await RunChangedAsync(tenantId, run.Id, ct);
        }
        catch (InvalidOperationException ex)
        {
            return BootstrapRunChange.Refused(ex.Message);
        }
    }

    public async Task<BootstrapRunChange> ResumeRunAsync(Guid tenantId, Guid clusterId, Guid runId, CancellationToken ct)
    {
        if (await GetRunAsync(tenantId, clusterId, runId, ct) is null)
        {
            return BootstrapRunChange.NotFound();
        }

        // Only a failed or cancelled run resumes; the service says so in its own words.
        try
        {
            await blueprints.ResumeAsync(tenantId, runId, ct);
            return await RunChangedAsync(tenantId, runId, ct);
        }
        catch (InvalidOperationException ex)
        {
            return BootstrapRunChange.Refused(ex.Message);
        }
    }

    public async Task<BootstrapRunChange> CancelRunAsync(Guid tenantId, Guid clusterId, Guid runId, CancellationToken ct)
    {
        if (await GetRunAsync(tenantId, clusterId, runId, ct) is not BootstrapRunView run)
        {
            return BootstrapRunChange.NotFound();
        }

        // The service quietly does nothing to a run that has finished. A caller asking to stop one
        // is told it already stopped, rather than handed back a run that looks untouched.
        if (run.Status is not (nameof(BootstrapRunStatus.Queued) or nameof(BootstrapRunStatus.Running)))
        {
            return BootstrapRunChange.Refused($"This run has already finished ({run.Status}); only a queued or running run can be cancelled.");
        }

        await blueprints.CancelAsync(tenantId, runId, ct);
        return await RunChangedAsync(tenantId, runId, ct);
    }

    // ── Rollouts ──

    public async Task<IReadOnlyList<BlueprintRolloutView>?> ListRolloutsAsync(Guid tenantId, Guid blueprintId, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct))
        {
            return null;
        }

        List<BlueprintRollout> rollouts = await blueprints.GetRolloutsForBlueprintAsync(tenantId, blueprintId, ct);
        return [.. rollouts.Select(RolloutView)];
    }

    public async Task<BlueprintRolloutChange> StartRolloutAsync(
        Guid tenantId, Guid blueprintId, IReadOnlyList<Guid> clusterIds, bool autoAdvance, string triggeredBy, CancellationToken ct)
    {
        if (!await BlueprintIsTheirsAsync(tenantId, blueprintId, ct))
        {
            return BlueprintRolloutChange.NotFound();
        }

        if (clusterIds.Count == 0)
        {
            return BlueprintRolloutChange.Invalid("A rollout needs at least one cluster.");
        }

        // A rollout updates clusters that were built from this blueprint — the page offers no
        // others. An "update" of a cluster never bootstrapped from it would install the whole
        // recipe there, which is a bootstrap and is asked for as one.
        List<(Guid ClusterId, string ClusterName)> built = await blueprints.GetBootstrappedClustersAsync(tenantId, blueprintId, ct);

        if (clusterIds.FirstOrDefault(id => built.All(b => b.ClusterId != id)) is Guid notBuilt && notBuilt != Guid.Empty)
        {
            return BlueprintRolloutChange.Refused(
                $"Cluster {notBuilt} was never bootstrapped from this blueprint, so a rollout cannot update it. Bootstrap it with BootstrapCluster.");
        }

        // The service refuses a second rollout of the same blueprint, then starts the first cluster.
        try
        {
            BlueprintRollout rollout = await blueprints.CreateRolloutAsync(tenantId, blueprintId, clusterIds, autoAdvance, triggeredBy, ct);
            return new BlueprintRolloutChange(BlueprintOutcome.Done, null, RolloutView(rollout));
        }
        catch (InvalidOperationException ex)
        {
            return BlueprintRolloutChange.Refused(ex.Message);
        }
    }

    public async Task<BlueprintRolloutChange> PromoteRolloutAsync(Guid tenantId, Guid blueprintId, Guid rolloutId, CancellationToken ct)
    {
        if (await FindRolloutAsync(tenantId, blueprintId, rolloutId, ct) is not BlueprintRollout rollout)
        {
            return BlueprintRolloutChange.NotFound();
        }

        // Promoting starts the next cluster. The service does nothing, and says nothing, when there
        // is no next cluster or one is still running; the caller is told which.
        if (rollout.Status != RolloutStatus.InProgress)
        {
            return BlueprintRolloutChange.Refused($"This rollout is {rollout.Status}; only one in progress can be promoted.");
        }

        if (rollout.Targets.Any(t => t.Status == RolloutTargetStatus.Running))
        {
            return BlueprintRolloutChange.Refused("A cluster in this rollout is still running; promote it once that run has finished.");
        }

        if (rollout.Targets.All(t => t.Status != RolloutTargetStatus.Pending))
        {
            return BlueprintRolloutChange.Refused("Every cluster in this rollout has been started; there is none left to promote.");
        }

        await blueprints.StartNextTargetAsync(tenantId, rolloutId, ct);
        return new BlueprintRolloutChange(
            BlueprintOutcome.Done, null, RolloutView((await blueprints.GetRolloutAsync(tenantId, rolloutId, ct))!));
    }

    public async Task<BlueprintRolloutChange> CancelRolloutAsync(Guid tenantId, Guid blueprintId, Guid rolloutId, CancellationToken ct)
    {
        if (await FindRolloutAsync(tenantId, blueprintId, rolloutId, ct) is not BlueprintRollout rollout)
        {
            return BlueprintRolloutChange.NotFound();
        }

        // Cancelling skips the clusters not yet started; the one running finishes its run.
        if (rollout.Status != RolloutStatus.InProgress)
        {
            return BlueprintRolloutChange.Refused($"This rollout is {rollout.Status}; only one in progress can be cancelled.");
        }

        await blueprints.CancelRolloutAsync(tenantId, rolloutId, ct);
        return new BlueprintRolloutChange(
            BlueprintOutcome.Done, null, RolloutView((await blueprints.GetRolloutAsync(tenantId, rolloutId, ct))!));
    }

    // ── Finding what was named, through its parent and the tenant ──

    private async Task<bool> BlueprintIsTheirsAsync(Guid tenantId, Guid blueprintId, CancellationToken ct)
    {
        await using FleetDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ClusterBlueprints.AnyAsync(b => b.Id == blueprintId && b.TenantId == tenantId, ct);
    }

    private async Task<bool> ClusterIsTheirsAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        await using FleetDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KubernetesClusters.AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct);
    }

    private async Task<BlueprintStep?> FindStepAsync(Guid tenantId, Guid blueprintId, Guid stepId, CancellationToken ct)
    {
        await using FleetDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.BlueprintSteps.AsNoTracking().FirstOrDefaultAsync(
            s => s.Id == stepId && s.BlueprintId == blueprintId && s.Blueprint.TenantId == tenantId, ct);
    }

    private async Task<bool> VariableIsTheirsAsync(Guid tenantId, Guid blueprintId, Guid variableId, CancellationToken ct)
    {
        await using FleetDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.BlueprintVariables.AnyAsync(
            v => v.Id == variableId && v.BlueprintId == blueprintId && v.Blueprint.TenantId == tenantId, ct);
    }

    private async Task<BlueprintRollout?> FindRolloutAsync(Guid tenantId, Guid blueprintId, Guid rolloutId, CancellationToken ct)
    {
        BlueprintRollout? rollout = await blueprints.GetRolloutAsync(tenantId, rolloutId, ct);
        return rollout?.BlueprintId == blueprintId ? rollout : null;
    }

    private async Task<BlueprintChange> ChangedAsync(Guid tenantId, Guid blueprintId, CancellationToken ct) =>
        BlueprintChange.Changed((await GetAsync(tenantId, blueprintId, ct))!);

    private async Task<BootstrapRunChange> RunChangedAsync(Guid tenantId, Guid runId, CancellationToken ct) =>
        new(BlueprintOutcome.Done, null, RunView((await blueprints.GetRunAsync(tenantId, runId, ct))!, withSteps: true));

    // ── What a caller is shown ──

    private static bool ProvisionsItsCluster(ClusterBlueprint blueprint) =>
        !string.IsNullOrWhiteSpace(blueprint.ProvisioningProvider);

    /// <summary>
    /// The parameters of a step a caller is not shown: a component form's passwords and the fields
    /// it keeps in the vault. The page opens such a step only for someone who may see secrets, and a
    /// token is never that someone.
    /// </summary>
    private static IReadOnlyList<string> Withheld(BlueprintStep step)
    {
        if (step.StepType != BlueprintStepType.Component || ComponentCatalog.GetByKey(step.Key) is not CatalogEntry entry)
        {
            return [];
        }

        return [.. entry.FormFields.Where(f => f.Type == FormFieldType.Password || f.StoreAsSecret).Select(f => f.Key)];
    }

    private static string? UnknownParameter(CatalogEntry entry, IReadOnlyDictionary<string, string>? parameters) =>
        parameters?.Keys.FirstOrDefault(k => entry.FormFields.All(f => f.Key != k));

    private static BlueprintView View(ClusterBlueprint blueprint, IReadOnlyList<BlueprintVariable> variables) => new(
        blueprint.Id, blueprint.Name, blueprint.Description, ProvisionsItsCluster(blueprint), blueprint.CreatedAt,
        [.. blueprint.Steps.OrderBy(s => s.Order).Select(StepView)],
        [.. variables.Select(v => new BlueprintVariableView(
            v.Id, v.Name, v.Description, v.DefaultValue,
            [.. v.Values.OrderBy(x => x.EnvironmentId).Select(x => new BlueprintVariableValueView(x.EnvironmentId, x.Value))]))]);

    private static BlueprintStepView StepView(BlueprintStep step)
    {
        IReadOnlyList<string> withheld = Withheld(step);
        Dictionary<string, string> stored = ClusterBlueprintService.DeserializeParams(step.ParametersJson);

        return new BlueprintStepView(
            step.Id, step.Order, step.StepType.ToString(), step.Key, step.Name, step.Namespace,
            stored.Where(p => !withheld.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value),
            [.. withheld.Where(stored.ContainsKey)]);
    }

    private static BootstrapRunView RunView(BootstrapRun run, bool withSteps) => new(
        run.Id, run.ClusterId, run.BlueprintId, run.BlueprintName, run.Status.ToString(), run.Mode.ToString(),
        run.TriggeredBy, run.CreatedAt, run.StartedAt, run.FinishedAt,
        withSteps
            ? [.. run.StepRuns.OrderBy(s => s.Order).Select(s => new BootstrapStepRunView(
                s.Order, s.StepType.ToString(), s.Key, s.Name, s.Namespace, s.Status.ToString(),
                s.Output, s.Error, s.StartedAt, s.FinishedAt))]
            : []);

    private static BlueprintRolloutView RolloutView(BlueprintRollout rollout) => new(
        rollout.Id, rollout.BlueprintId, rollout.Status.ToString(), rollout.AutoAdvance, rollout.TriggeredBy,
        rollout.CreatedAt, rollout.FinishedAt,
        [.. rollout.Targets.OrderBy(t => t.Order).Select(t => new BlueprintRolloutTargetView(
            t.ClusterId, t.ClusterName, t.Order, t.Status.ToString(), t.BootstrapRunId, t.StartedAt, t.FinishedAt))]);
}
