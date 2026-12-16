namespace EntKube.Contracts.Fleet;

/// <summary>How an operation on a blueprint, a run or a rollout ended.</summary>
public enum BlueprintOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such blueprint, step, variable, environment, cluster, run or rollout in this tenant — or one
    /// named through a parent it does not belong to. Another tenant's is answered exactly the same.
    /// </summary>
    NotFound,

    /// <summary>
    /// Well asked, but not now: a name already taken, a run already in progress, a run that has
    /// already finished. Nothing was changed.
    /// </summary>
    Refused,

    /// <summary>The request itself is wrong: a blank name, an unknown catalog key, a parameter the form does not have.</summary>
    Invalid,
}

/// <summary>A blueprint as it appears in a list.</summary>
/// <param name="ProvisionsItsCluster">
/// True for a blueprint that creates its own cloud cluster before installing anything. Those are
/// run from the Blueprints page only.
/// </param>
public sealed record BlueprintSummary(
    Guid Id, string Name, string? Description, bool ProvisionsItsCluster, DateTime CreatedAt);

/// <summary>A blueprint with its steps, in the order they run, and its variables.</summary>
public sealed record BlueprintView(
    Guid Id, string Name, string? Description, bool ProvisionsItsCluster, DateTime CreatedAt,
    IReadOnlyList<BlueprintStepView> Steps, IReadOnlyList<BlueprintVariableView> Variables);

/// <summary>One step of a recipe: a catalog component, or a data service (cnpg, redis, rabbitmq).</summary>
/// <param name="Type">Component, Service or ProvisionCluster.</param>
/// <param name="Parameters">The step's parameters, without the withheld ones.</param>
/// <param name="WithheldParameters">
/// Parameters the step holds but that are not shown: the component form's passwords and secrets.
/// They are kept when the step is changed without them.
/// </param>
public sealed record BlueprintStepView(
    Guid Id, int Order, string Type, string Key, string Name, string? Namespace,
    IReadOnlyDictionary<string, string> Parameters, IReadOnlyList<string> WithheldParameters);

/// <summary>A <c>${name}</c> a step's parameters can use, with its value in each environment that has one.</summary>
public sealed record BlueprintVariableView(
    Guid Id, string Name, string? Description, string? DefaultValue,
    IReadOnlyList<BlueprintVariableValueView> Values);

public sealed record BlueprintVariableValueView(Guid EnvironmentId, string Value);

/// <summary>
/// A change to a recipe, answered with the whole blueprint as it is afterwards — so a caller sees
/// the order its step landed in and the id it was given without asking again.
/// </summary>
public sealed record BlueprintChange(BlueprintOutcome Outcome, string? Refusal, BlueprintView? Blueprint)
{
    public static BlueprintChange NotFound() => new(BlueprintOutcome.NotFound, null, null);

    public static BlueprintChange Refused(string why) => new(BlueprintOutcome.Refused, why, null);

    public static BlueprintChange Invalid(string why) => new(BlueprintOutcome.Invalid, why, null);

    public static BlueprintChange Changed(BlueprintView blueprint) => new(BlueprintOutcome.Done, null, blueprint);
}

/// <summary>A step to add: what it installs, and where.</summary>
/// <param name="Type">"component" or "service".</param>
/// <param name="Key">A catalog key for a component; cnpg, redis or rabbitmq for a service.</param>
/// <param name="Name">The release or instance name. A component defaults to the catalog's release name, a service to its kind.</param>
/// <param name="Namespace">A component defaults to the catalog's namespace, a service to "default".</param>
/// <param name="Parameters">For a component, laid over its form's defaults.</param>
public sealed record BlueprintStepRequest(
    string Type, string Key, string? Name, string? Namespace, IReadOnlyDictionary<string, string>? Parameters);

/// <summary>A change to a step. Whatever is null is kept.</summary>
/// <param name="Parameters">Replaces the step's parameters, except that a withheld one not sent is kept.</param>
public sealed record BlueprintStepChangeRequest(
    string? Name, string? Namespace, IReadOnlyDictionary<string, string>? Parameters);

/// <summary>What capturing a cluster as a blueprint made, and what it could not capture.</summary>
public sealed record BlueprintCapture(
    BlueprintOutcome Outcome, string? Refusal, BlueprintView? Blueprint,
    int ComponentSteps, int ServiceSteps, int VariablesCreated, IReadOnlyList<string> Skipped)
{
    public static BlueprintCapture NotFound() => new(BlueprintOutcome.NotFound, null, null, 0, 0, 0, []);

    public static BlueprintCapture Refused(string why) => new(BlueprintOutcome.Refused, why, null, 0, 0, 0, []);

    public static BlueprintCapture Invalid(string why) => new(BlueprintOutcome.Invalid, why, null, 0, 0, 0, []);
}

/// <summary>A blueprint's variables as they would resolve on one cluster, and the references nothing resolves.</summary>
public sealed record BlueprintPreview(
    IReadOnlyList<BlueprintPreviewVariable> Variables, IReadOnlyList<string> UnresolvedReferences);

public sealed record BlueprintPreviewVariable(string Name, string? Value, bool Resolved);

/// <summary>A blueprint run on a cluster — a bootstrap, or one cluster's part of a rollout.</summary>
/// <param name="Status">Queued, Running, Succeeded, Failed or Cancelled.</param>
/// <param name="Mode">Bootstrap, or Update for a rollout's run.</param>
/// <param name="Steps">Empty in a list; each step's status, output and error when one run is read.</param>
public sealed record BootstrapRunView(
    Guid Id, Guid ClusterId, Guid BlueprintId, string BlueprintName, string Status, string Mode,
    string? TriggeredBy, DateTime CreatedAt, DateTime? StartedAt, DateTime? FinishedAt,
    IReadOnlyList<BootstrapStepRunView> Steps);

/// <summary>
/// One step of a run. Its resolved parameters are not here: they hold the recipe's passwords with
/// every variable filled in.
/// </summary>
public sealed record BootstrapStepRunView(
    int Order, string Type, string Key, string Name, string? Namespace, string Status,
    string? Output, string? Error, DateTime? StartedAt, DateTime? FinishedAt);

public sealed record BootstrapRunChange(BlueprintOutcome Outcome, string? Refusal, BootstrapRunView? Run)
{
    public static BootstrapRunChange NotFound() => new(BlueprintOutcome.NotFound, null, null);

    public static BootstrapRunChange Refused(string why) => new(BlueprintOutcome.Refused, why, null);

    public static BootstrapRunChange Invalid(string why) => new(BlueprintOutcome.Invalid, why, null);
}

/// <summary>A changed recipe pushed to the clusters built from it, one cluster at a time.</summary>
/// <param name="Status">InProgress, Completed, Failed or Cancelled.</param>
/// <param name="AutoAdvance">Whether the next cluster starts by itself when one succeeds; otherwise it is promoted.</param>
public sealed record BlueprintRolloutView(
    Guid Id, Guid BlueprintId, string Status, bool AutoAdvance, string? TriggeredBy,
    DateTime CreatedAt, DateTime? FinishedAt, IReadOnlyList<BlueprintRolloutTargetView> Targets);

/// <param name="Status">Pending, Running, Succeeded, Failed or Skipped.</param>
/// <param name="RunId">The run this cluster's update is, once it has started.</param>
public sealed record BlueprintRolloutTargetView(
    Guid ClusterId, string ClusterName, int Order, string Status, Guid? RunId,
    DateTime? StartedAt, DateTime? FinishedAt);

public sealed record BlueprintRolloutChange(BlueprintOutcome Outcome, string? Refusal, BlueprintRolloutView? Rollout)
{
    public static BlueprintRolloutChange NotFound() => new(BlueprintOutcome.NotFound, null, null);

    public static BlueprintRolloutChange Refused(string why) => new(BlueprintOutcome.Refused, why, null);

    public static BlueprintRolloutChange Invalid(string why) => new(BlueprintOutcome.Invalid, why, null);
}

/// <summary>
/// Cluster blueprints for callers outside the Blueprints page: writing a recipe, bootstrapping a
/// cluster with it, and rolling a changed recipe out to the clusters built from it.
///
/// <para>Every method takes the tenant and treats anything of another tenant's as not there. An id
/// named through a parent — a step through its blueprint, a run through its cluster — must belong
/// to that parent, or it is not found either.</para>
/// </summary>
public interface IBlueprintOperations
{
    Task<IReadOnlyList<BlueprintSummary>> ListAsync(Guid tenantId, CancellationToken ct);

    Task<BlueprintView?> GetAsync(Guid tenantId, Guid blueprintId, CancellationToken ct);

    Task<BlueprintChange> CreateAsync(Guid tenantId, string name, string? description, CancellationToken ct);

    Task<BlueprintChange> RenameAsync(Guid tenantId, Guid blueprintId, string name, string? description, CancellationToken ct);

    Task<BlueprintOutcome> DeleteAsync(Guid tenantId, Guid blueprintId, CancellationToken ct);

    Task<BlueprintCapture> CaptureClusterAsync(Guid tenantId, Guid clusterId, string name, string? description, CancellationToken ct);

    Task<BlueprintChange> AddStepAsync(Guid tenantId, Guid blueprintId, BlueprintStepRequest step, CancellationToken ct);

    Task<BlueprintChange> ChangeStepAsync(Guid tenantId, Guid blueprintId, Guid stepId, BlueprintStepChangeRequest change, CancellationToken ct);

    /// <param name="direction">-1 to run earlier, +1 to run later. A step already first or last stays where it is.</param>
    Task<BlueprintChange> MoveStepAsync(Guid tenantId, Guid blueprintId, Guid stepId, int direction, CancellationToken ct);

    Task<BlueprintChange> RemoveStepAsync(Guid tenantId, Guid blueprintId, Guid stepId, CancellationToken ct);

    Task<BlueprintChange> AddVariableAsync(Guid tenantId, Guid blueprintId, string name, string? description, string? defaultValue, CancellationToken ct);

    Task<BlueprintChange> ChangeVariableAsync(Guid tenantId, Guid blueprintId, Guid variableId, string name, string? description, string? defaultValue, CancellationToken ct);

    Task<BlueprintChange> RemoveVariableAsync(Guid tenantId, Guid blueprintId, Guid variableId, CancellationToken ct);

    /// <param name="value">Null or blank clears the environment's value, so the default applies there.</param>
    Task<BlueprintChange> SetVariableValueAsync(Guid tenantId, Guid blueprintId, Guid variableId, Guid environmentId, string? value, CancellationToken ct);

    /// <returns>Null when the blueprint or the cluster is not the tenant's.</returns>
    Task<BlueprintPreview?> PreviewAsync(Guid tenantId, Guid blueprintId, Guid clusterId, CancellationToken ct);

    /// <returns>Null when the cluster is not the tenant's.</returns>
    Task<IReadOnlyList<BootstrapRunView>?> ListRunsAsync(Guid tenantId, Guid clusterId, CancellationToken ct);

    Task<BootstrapRunView?> GetRunAsync(Guid tenantId, Guid clusterId, Guid runId, CancellationToken ct);

    /// <param name="overrides">Per step id, parameters laid over the step's for this run only.</param>
    /// <param name="triggeredBy">Who asked, recorded on the run.</param>
    Task<BootstrapRunChange> BootstrapAsync(
        Guid tenantId, Guid clusterId, Guid blueprintId,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>>? overrides, string triggeredBy, CancellationToken ct);

    Task<BootstrapRunChange> ResumeRunAsync(Guid tenantId, Guid clusterId, Guid runId, CancellationToken ct);

    Task<BootstrapRunChange> CancelRunAsync(Guid tenantId, Guid clusterId, Guid runId, CancellationToken ct);

    /// <returns>Null when the blueprint is not the tenant's.</returns>
    Task<IReadOnlyList<BlueprintRolloutView>?> ListRolloutsAsync(Guid tenantId, Guid blueprintId, CancellationToken ct);

    Task<BlueprintRolloutChange> StartRolloutAsync(
        Guid tenantId, Guid blueprintId, IReadOnlyList<Guid> clusterIds, bool autoAdvance, string triggeredBy, CancellationToken ct);

    Task<BlueprintRolloutChange> PromoteRolloutAsync(Guid tenantId, Guid blueprintId, Guid rolloutId, CancellationToken ct);

    Task<BlueprintRolloutChange> CancelRolloutAsync(Guid tenantId, Guid blueprintId, Guid rolloutId, CancellationToken ct);
}
