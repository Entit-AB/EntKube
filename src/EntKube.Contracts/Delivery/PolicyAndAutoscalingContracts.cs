namespace EntKube.Contracts.Delivery;

/// <summary>How a change to an environment's policies or an app's autoscalers ended.</summary>
public enum GovernanceOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such environment, app, policy or autoscaler in this tenant — or one named through an app or
    /// environment it does not belong to. Another tenant's is answered exactly the same.
    /// </summary>
    NotFound,

    /// <summary>Well asked, but it clashes with what is there: a name taken, a workload already scaled.</summary>
    Refused,

    /// <summary>The request itself is wrong: an unknown policy type or mode, a list a policy cannot use.</summary>
    Invalid,
}

// ── Kyverno ──

/// <summary>Who signs the images a signature-verifying policy admits.</summary>
/// <param name="ImagePatterns">Image globs the rule applies to, e.g. <c>registry.example.com/*</c>.</param>
/// <param name="PublicKey">A cosign public key (PEM). Set this, or the keyless issuer and subject.</param>
/// <param name="Required">When true an unsigned image is refused; when false only signatures that exist are checked.</param>
public sealed record ImageSignatureRules(
    IReadOnlyList<string> ImagePatterns, string? PublicKey, string? Issuer, string? Subject, bool Required);

/// <summary>One of an environment's Kyverno policies.</summary>
/// <param name="Type">The built-in policy, or <c>Custom</c>.</param>
/// <param name="Mode"><c>Audit</c> reports what it would refuse; <c>Enforce</c> refuses it.</param>
/// <param name="Name">A custom policy's name; null for a built-in one.</param>
/// <param name="Values">The registries or labels of a policy that takes a list; null otherwise.</param>
/// <param name="Signatures">The signing rules of image signature verification; null otherwise.</param>
/// <param name="Yaml">A custom policy's YAML; null for a built-in one.</param>
public sealed record KyvernoPolicyView(
    Guid Id, string Type, string Mode, string? Name,
    IReadOnlyList<string>? Values, ImageSignatureRules? Signatures, string? Yaml, DateTime UpdatedAt);

/// <summary>An environment's policies, and whether Kyverno runs on any of its clusters to enforce them.</summary>
public sealed record KyvernoPolicyList(bool KyvernoInstalled, IReadOnlyList<KyvernoPolicyView> Policies);

/// <summary>A built-in policy switched on, changed or off: what it was and what it is now (null when off).</summary>
public sealed record KyvernoPolicyChange(
    GovernanceOutcome Outcome, string? Refusal, KyvernoPolicyView? Previous, KyvernoPolicyView? Current);

/// <summary>A custom policy added, or why not.</summary>
public sealed record KyvernoCustomPolicyAdded(GovernanceOutcome Outcome, string? Refusal, KyvernoPolicyView? Policy);

/// <summary>One namespace (or one cluster's cluster-wide policy) an apply reached, and what it said.</summary>
public sealed record GovernanceApplyTarget(string Target, bool Success, string Output);

/// <summary>Everything an apply reached. Partial success is reported target by target.</summary>
public sealed record GovernanceApply(IReadOnlyList<GovernanceApplyTarget> Targets);

/// <summary>What detecting found live and adopted, and what it could not read or would not adopt.</summary>
public sealed record KyvernoDetection(int Detected, IReadOnlyList<string> PolicyNames, IReadOnlyList<string> Errors);

/// <summary>One policy rule's verdict on one resource.</summary>
public sealed record KyvernoFinding(
    string Cluster, string Namespace, string? Rule, string Result, string? Message, string? Severity,
    string ResourceKind, string ResourceName, DateTimeOffset? Timestamp);

/// <summary>How one policy stands across the environment's app namespaces, with what needs attention.</summary>
public sealed record KyvernoPolicyResult(
    string Policy, int Pass, int Fail, int Warn, int Error, int Skip, IReadOnlyList<KyvernoFinding> Findings);

/// <summary>A cluster or namespace whose results could not be read, and why.</summary>
public sealed record KyvernoReportGap(string Cluster, string? Namespace, string Reason);

/// <summary>
/// The policy results Kyverno recorded for an environment's app namespaces. <c>Complete</c> is false
/// when any namespace could not be read: an empty answer then is not a clean one.
/// </summary>
public sealed record KyvernoResults(
    bool Complete, int NamespacesAsked, int NamespacesRead,
    IReadOnlyList<KyvernoPolicyResult> Policies, IReadOnlyList<KyvernoReportGap> Gaps);

/// <summary>
/// An environment's Kyverno admission policies, as the Governance tab manages them — everything
/// resolved through the tenant, so another tenant's environment is not found.
/// </summary>
public interface IKyvernoPolicyOperations
{
    /// <summary>The environment's policies, or null when the environment is not this tenant's.</summary>
    Task<KyvernoPolicyList?> ListAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default);

    /// <summary>The results read live from the clusters, or null when the environment is not this tenant's.</summary>
    Task<KyvernoResults?> GetResultsAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default);

    /// <summary>Switches a built-in policy on, or changes its mode and settings.</summary>
    Task<KyvernoPolicyChange> SetAsync(
        Guid tenantId, Guid environmentId, string policyType, string? mode,
        IReadOnlyList<string>? values, ImageSignatureRules? signatures, CancellationToken ct = default);

    /// <summary>Switches a built-in policy off.</summary>
    Task<KyvernoPolicyChange> DisableAsync(Guid tenantId, Guid environmentId, string policyType, CancellationToken ct = default);

    /// <summary>Adds a custom validating policy, in audit mode unless told otherwise.</summary>
    Task<KyvernoCustomPolicyAdded> AddCustomAsync(
        Guid tenantId, Guid environmentId, string name, string? mode, string yaml, CancellationToken ct = default);

    /// <summary>Removes one of the environment's custom policies.</summary>
    Task<GovernanceOutcome> RemoveCustomAsync(Guid tenantId, Guid environmentId, Guid policyId, CancellationToken ct = default);

    /// <summary>Applies the policies into every app namespace of the environment, or null when it is not this tenant's.</summary>
    Task<GovernanceApply?> ApplyAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default);

    /// <summary>Reads the policies live in the app namespaces and adopts the ones not yet known.</summary>
    Task<KyvernoDetection?> DetectAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default);
}

// ── Autoscaling ──

/// <summary>One of an app's autoscalers in an environment.</summary>
/// <param name="Kind"><c>ScaledObject</c> (KEDA), <c>Hpa</c> (a plain HorizontalPodAutoscaler) or <c>Custom</c> (YAML).</param>
/// <param name="Triggers">A ScaledObject's KEDA triggers, as YAML.</param>
/// <param name="Behavior">An HPA's scaling behaviour, as YAML.</param>
/// <param name="Yaml">A custom autoscaler's YAML.</param>
public sealed record AutoscalerView(
    Guid Id, string Name, string Kind, string? TargetKind, string? TargetName,
    int? MinReplicas, int? MaxReplicas, int? PollingInterval, int? CooldownPeriod, string? Triggers,
    int? TargetCpuUtilization, int? TargetMemoryUtilization, string? Behavior, string? Yaml, DateTime UpdatedAt);

/// <summary>An app's autoscalers in an environment, and whether KEDA runs on any of its clusters.</summary>
public sealed record AutoscalerList(bool KedaInstalled, IReadOnlyList<AutoscalerView> Autoscalers);

/// <summary>An autoscaler as it is asked for. Which fields count depends on <c>Kind</c>.</summary>
public sealed record AutoscalerRequest(
    string? Kind, string? Name, string? TargetKind, string? TargetName,
    int? MinReplicas, int? MaxReplicas, int? PollingInterval, int? CooldownPeriod, string? Triggers,
    int? TargetCpuUtilization, int? TargetMemoryUtilization, string? Behavior, string? Yaml);

/// <summary>An autoscaler created or changed: what it was (null when new) and what it is now.</summary>
public sealed record AutoscalerChange(
    GovernanceOutcome Outcome, string? Refusal, AutoscalerView? Previous, AutoscalerView? Current);

/// <summary>An autoscaler found live in one of the app's namespaces.</summary>
/// <param name="Owner"><c>EntKube</c>, <c>Keda</c> (the HPA a ScaledObject made) or <c>External</c>.</param>
/// <param name="Conflict">Set when another autoscaler scales the same workload.</param>
public sealed record LiveAutoscalerView(
    string Cluster, string Namespace, string Kind, string Name, string TargetKind, string TargetName,
    int? MinReplicas, int? MaxReplicas, int? CurrentReplicas, int? DesiredReplicas,
    string Summary, string? StatusNote, string Owner, string? OwnerName, string? Conflict);

/// <summary>
/// What a scan of the app's namespaces found. <c>NotApplied</c> is only filled when every namespace
/// was read: nothing is called missing from a cluster that could not be read.
/// </summary>
public sealed record AutoscalerScan(
    IReadOnlyList<string> ScannedTargets, IReadOnlyList<LiveAutoscalerView> Live,
    IReadOnlyList<string> Errors, IReadOnlyList<string> NotApplied);

/// <summary>
/// An app's autoscalers in one environment, as the Autoscaling tab manages them. The app and the
/// environment must both be the tenant's, and an autoscaler is only ever reached through its own.
/// </summary>
public interface IAutoscalerOperations
{
    Task<AutoscalerList?> ListAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default);

    Task<AutoscalerScan?> ScanAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default);

    Task<AutoscalerChange> CreateAsync(
        Guid tenantId, Guid appId, Guid environmentId, AutoscalerRequest request, CancellationToken ct = default);

    Task<AutoscalerChange> UpdateAsync(
        Guid tenantId, Guid appId, Guid environmentId, Guid autoscalerId, AutoscalerRequest request, CancellationToken ct = default);

    Task<GovernanceOutcome> DeleteAsync(
        Guid tenantId, Guid appId, Guid environmentId, Guid autoscalerId, CancellationToken ct = default);

    Task<GovernanceApply?> ApplyAsync(Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default);
}
