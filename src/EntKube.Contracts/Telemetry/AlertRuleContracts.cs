namespace EntKube.Contracts.Telemetry;

// The Alerting tab's two kinds of rule, for a caller that has no page.
//
// A routing rule decides where an incident goes: "critical alerts from the payments namespace go to
// the payments pager", or "drop alerts named Watchdog". A telemetry alert rule decides when EntKube
// raises an incident of its own from the logs, traces and browser data it holds: "more than five
// error logs a minute from billing". Both answer with IncidentChange, so a request is done, not
// found, invalid, refused or failed in the same words as the incident routes.

/// <summary>
/// A routing rule as the Routing tab lists it. The channel is named, never described: a channel's
/// configuration holds its webhook address, tokens and signing secrets.
/// </summary>
/// <param name="Priority">Lower runs first; the first rule that matches decides.</param>
/// <param name="ChannelId">Where a matching incident goes; null for a rule that only suppresses.</param>
/// <param name="ChannelName">The channel's name, or null when the rule has none.</param>
/// <param name="SuppressIncident">A matching alert is dropped before it becomes an incident.</param>
/// <param name="MatchClusterId">Only alerts from this cluster; null for every cluster.</param>
public sealed record RoutingRuleView(
    Guid Id,
    string Name,
    int Priority,
    bool IsEnabled,
    bool SuppressIncident,
    Guid? ChannelId,
    string? ChannelName,
    string? MatchAlertName,
    string? MatchSeverity,
    string? MatchNamespace,
    string? MatchLabelKey,
    string? MatchLabelValue,
    Guid? MatchClusterId);

/// <summary>A routing rule as asked for: the whole rule, as the Routing tab's form sends it.</summary>
/// <param name="Priority">0 to 999; when not given, a new rule goes 10 after the last (0 for the first) and a changed rule keeps its own.</param>
/// <param name="ChannelId">Required unless <paramref name="SuppressIncident"/>; ignored when it is.</param>
/// <param name="IsEnabled">True when not given.</param>
public sealed record NewRoutingRule(
    string? Name,
    int? Priority,
    Guid? ChannelId,
    bool SuppressIncident,
    bool? IsEnabled,
    string? MatchAlertName,
    string? MatchSeverity,
    string? MatchNamespace,
    string? MatchLabelKey,
    string? MatchLabelValue,
    Guid? MatchClusterId);

/// <summary>An alert to try the rules on, as the Routing tab's "test a match" panel takes it.</summary>
/// <param name="Labels">The alert's labels; null or empty means it carries none.</param>
public sealed record RoutingMatchQuestion(
    Guid? ClusterId,
    string? AlertName,
    string? Severity,
    string? Namespace,
    IReadOnlyDictionary<string, string>? Labels);

/// <summary>
/// Which rule would catch the alert. Null when none would, and then the incident goes to every
/// switched-on channel.
/// </summary>
public sealed record RoutingMatchView(RoutingRuleView? Rule);

/// <summary>
/// A telemetry alert rule: what EntKube watches in its own logs, traces and browser data, and when
/// that becomes an incident.
/// </summary>
/// <param name="Kind">
/// TraceErrorRate, TraceLatencyP95, LogErrorRate, LogQuery, NewErrorIssues, RumErrorRate or
/// RumLcpP75 — and SyntheticCheck or SloBudget for a rule a synthetic check or an objective owns.
/// </param>
/// <param name="ManagedBy">
/// "SyntheticCheck" or "SloBudget" when a check or an objective owns the rule: it is changed there,
/// never here. Null for a rule of the tenant's own.
/// </param>
/// <param name="Threshold">In the kind's unit: percent, milliseconds, per minute, a value or issues.</param>
public sealed record TelemetryRuleView(
    Guid Id,
    string Name,
    string Kind,
    bool IsEnabled,
    Guid? ClusterId,
    Guid? SiteId,
    string? Service,
    string? Namespace,
    string? MatchText,
    string? Query,
    double Threshold,
    int WindowMinutes,
    string Severity,
    string? RunbookUrl,
    string? ManagedBy,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>A telemetry alert rule as asked for: the whole rule, as the Rules tab's form sends it.</summary>
/// <param name="SiteId">The RUM site, for the two RUM kinds; its linked cluster is the one the incident is filed on.</param>
/// <param name="WindowMinutes">1 to 1440; 5 when not given.</param>
/// <param name="Severity">critical, warning or info; warning when not given.</param>
/// <param name="IsEnabled">True when not given.</param>
public sealed record NewTelemetryRule(
    string? Name,
    string? Kind,
    Guid? ClusterId,
    Guid? SiteId,
    string? Service,
    string? Namespace,
    string? MatchText,
    string? Query,
    double? Threshold,
    int? WindowMinutes,
    string? Severity,
    string? RunbookUrl,
    bool? IsEnabled);

/// <summary>The Alerting tab's routing rules and telemetry alert rules, for a caller that has no page.</summary>
public interface IAlertRuleOperations
{
    /// <summary>The tenant's routing rules, in the order they are tried.</summary>
    Task<IReadOnlyList<RoutingRuleView>> ListRoutingRulesAsync(Guid tenantId, CancellationToken ct = default);

    Task<RoutingRuleView?> GetRoutingRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default);

    Task<IncidentChange<RoutingRuleView>> CreateRoutingRuleAsync(Guid tenantId, NewRoutingRule rule, CancellationToken ct = default);

    /// <summary>Replaces a routing rule with the one given.</summary>
    Task<IncidentChange<RoutingRuleView>> UpdateRoutingRuleAsync(
        Guid tenantId, Guid ruleId, NewRoutingRule rule, CancellationToken ct = default);

    Task<IncidentChange> DeleteRoutingRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default);

    /// <summary>Which rule would catch an alert like the one described, as the alert itself would be asked.</summary>
    Task<IncidentChange<RoutingMatchView>> MatchRoutingRuleAsync(
        Guid tenantId, RoutingMatchQuestion question, CancellationToken ct = default);

    /// <summary>The tenant's telemetry alert rules by name, those a check or an objective owns among them.</summary>
    Task<IReadOnlyList<TelemetryRuleView>> ListTelemetryRulesAsync(Guid tenantId, CancellationToken ct = default);

    Task<TelemetryRuleView?> GetTelemetryRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default);

    Task<IncidentChange<TelemetryRuleView>> CreateTelemetryRuleAsync(
        Guid tenantId, NewTelemetryRule rule, CancellationToken ct = default);

    /// <summary>Replaces a telemetry alert rule with the one given.</summary>
    Task<IncidentChange<TelemetryRuleView>> UpdateTelemetryRuleAsync(
        Guid tenantId, Guid ruleId, NewTelemetryRule rule, CancellationToken ct = default);

    /// <summary>Switches a rule on or off. Off resolves the incidents it has open.</summary>
    Task<IncidentChange> SetTelemetryRuleEnabledAsync(
        Guid tenantId, Guid ruleId, bool enabled, CancellationToken ct = default);

    /// <summary>Deletes a rule and resolves the incidents it has open.</summary>
    Task<IncidentChange> DeleteTelemetryRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default);
}
