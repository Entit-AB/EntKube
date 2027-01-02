namespace EntKube.Contracts.Telemetry;

/// <summary>How a request about a tenant's incidents, maintenance windows or silences ended.</summary>
public enum IncidentOutcome
{
    /// <summary>It was done.</summary>
    Done,

    /// <summary>
    /// No such incident, maintenance window or cluster in this tenant. Another tenant's is answered
    /// the same, and so is a list of incidents that names even one that is not the tenant's.
    /// </summary>
    NotFound,

    /// <summary>
    /// The request itself is wrong: a note the page would not take, a window that ends before it
    /// starts, a silence with no matcher, no comment, or longer than a week.
    /// </summary>
    Invalid,

    /// <summary>
    /// Well asked, but it clashes with what is there: acknowledging an incident that is not firing,
    /// resolving one already resolved, asking a cluster with no Prometheus for its alerts.
    /// </summary>
    Refused,

    /// <summary>It got past every check here, and the cluster or Alertmanager refused it; the refusal says why.</summary>
    Failed,
}

/// <summary>How a request ended, and why when it did not end done.</summary>
public sealed record IncidentChange(IncidentOutcome Outcome, string? Refusal)
{
    public static readonly IncidentChange Done = new(IncidentOutcome.Done, null);

    public static readonly IncidentChange NotFound = new(IncidentOutcome.NotFound, null);
}

/// <summary>How a request ended, with what it made, changed or read when it was done.</summary>
public sealed record IncidentChange<T>(IncidentOutcome Outcome, string? Refusal, T? Value) where T : class
{
    public static readonly IncidentChange<T> NotFound = new(IncidentOutcome.NotFound, null, null);
}

/// <summary>A note somebody wrote on an incident.</summary>
public sealed record IncidentNoteView(Guid Id, string Author, string Content, DateTime CreatedAt);

/// <summary>
/// One time an incident was sent to one of the tenant's notification channels: which channel, by
/// name and type, whether it went through, and the error when it did not. Never the channel's
/// configuration: that holds its webhook address, tokens and signing secrets.
/// </summary>
/// <param name="Error">What went wrong, with anything from the channel's configuration taken out of it.</param>
public sealed record IncidentDeliveryView(
    Guid Id, string Channel, string ChannelType, bool IsFiring, bool Success, string? Error, DateTime SentAt);

/// <summary>An incident as the Incidents page shows it opened: the alert, who has it, its notes and where it was sent.</summary>
/// <param name="Labels">The alert's labels as Alertmanager sent them; empty when they could not be read.</param>
/// <param name="Deliveries">The latest thirty, newest first.</param>
public sealed record IncidentDetailView(
    Guid Id, Guid ClusterId, string ClusterName, string AlertName, string Severity, string Summary, string Description,
    string? RunbookUrl, IReadOnlyDictionary<string, string> Labels, IncidentStatus Status, DateTime StartsAt, DateTime? EndsAt,
    string? AcknowledgedBy, DateTime? AcknowledgedAt, DateTime? ResolvedAt, string? AssignedTo, DateTime? AssignedAt,
    DateTime? EscalatedAt, IReadOnlyList<IncidentNoteView> Notes, IReadOnlyList<IncidentDeliveryView> Deliveries);

/// <summary>
/// Open incidents that share a cause — the same alert firing on one cluster — as one group, so a
/// node failure that fires on thirty pods is one thing to look at.
/// </summary>
/// <param name="Severity">The highest among the group's incidents.</param>
/// <param name="LeadIncidentId">The one incident that stands for the group.</param>
public sealed record IncidentGroupView(
    string Key, string AlertName, Guid ClusterId, string ClusterName, Guid? EnvironmentId, string EnvironmentName,
    string Severity, int Count, DateTime EarliestStartsAt, DateTime LatestStartsAt, IReadOnlyList<string> Namespaces,
    IReadOnlyList<Guid> IncidentIds, Guid LeadIncidentId, bool AnyAcknowledged, string Summary, string RunbookUrl);

/// <summary>How many incidents began on one day.</summary>
public sealed record DailyIncidentCountView(DateTime Date, int Count);

/// <summary>An alert (or a cluster) and how many incidents it raised in the window.</summary>
public sealed record AlertFrequencyView(string Name, string Severity, int Count);

/// <summary>
/// The alerting figures the analytics tab shows over a window: how many incidents began in it, how
/// many are open now and of what severity, how long they took to acknowledge and resolve, and which
/// alerts and clusters raised the most.
/// </summary>
/// <param name="Total">Incidents that began inside the window.</param>
/// <param name="Open">Incidents open now, whenever they began; <c>Critical</c> and <c>Warning</c> count these.</param>
public sealed record IncidentStatsView(
    int WindowDays, int Total, int Open, int Active, int Acknowledged, int Resolved, int Critical, int Warning,
    double? MttrMinutes, double? MttaMinutes, IReadOnlyList<DailyIncidentCountView> Daily,
    IReadOnlyList<AlertFrequencyView> TopAlerts, IReadOnlyList<AlertFrequencyView> ByCluster);

/// <summary>Which incidents a request about many changed, and which were already as asked.</summary>
public sealed record IncidentBulkView(IReadOnlyList<Guid> Changed, IReadOnlyList<Guid> Unchanged);

/// <summary>How many of the tenant's channels an incident was sent to again.</summary>
public sealed record ReNotifyView(int ChannelsNotified);

/// <summary>A maintenance window: a time when a cluster (or every cluster, with none named) is expected to be down.</summary>
/// <param name="Kind">Planned, which owes the agreement's notice, or Emergency, which does not.</param>
/// <param name="AnnouncedAt">When the customer was told, when that was not when the window was recorded.</param>
public sealed record MaintenanceWindowView(
    Guid Id, string Title, string? Description, Guid? ClusterId, string? ClusterName, DateTime StartsAt, DateTime EndsAt,
    string Kind, DateTime? AnnouncedAt, string CreatedBy, DateTime CreatedAt);

/// <summary>A maintenance window to schedule, as the Maintenance tab's form takes it.</summary>
/// <param name="ClusterId">The cluster it covers; null for every cluster of the tenant's.</param>
/// <param name="Kind">Planned (the default) or Emergency.</param>
public sealed record NewMaintenanceWindow(
    string? Title, string? Description, Guid? ClusterId, DateTime? StartsAt, DateTime? EndsAt, string? Kind, DateTime? AnnouncedAt);

/// <summary>An alert Alertmanager holds now, firing or silenced.</summary>
public sealed record FiringAlertView(
    string Name, string Severity, string Summary, string Description, string State, string Fingerprint, string RunbookUrl,
    DateTime StartsAt, DateTime EndsAt, IReadOnlyDictionary<string, string> Labels);

/// <summary>One label an Alertmanager silence matches on.</summary>
public sealed record SilenceMatcherView(string Name, string Value, bool IsRegex, bool IsEqual);

/// <summary>An Alertmanager silence: which alerts it keeps quiet, until when, who made it and why.</summary>
public sealed record SilenceView(
    string Id, string State, string Comment, string CreatedBy, DateTime StartsAt, DateTime EndsAt,
    IReadOnlyList<SilenceMatcherView> Matchers);

/// <summary>A label an alert must carry, with exactly this value, to be silenced.</summary>
public sealed record NewSilenceMatcher(string? Name, string? Value);

/// <summary>A silence to add, from now for the hours given.</summary>
public sealed record NewSilence(IReadOnlyList<NewSilenceMatcher>? Matchers, int? DurationHours, string? Comment);

/// <summary>
/// The Incidents page, the Maintenance tab and an Alerts tab's silences, for a caller that has no
/// page.
///
/// <para>Every method takes the tenant first and answers <see cref="IncidentOutcome.NotFound"/> (or
/// null) for anything that is not the tenant's. A write that would change nothing — acknowledging
/// what is not firing, resolving what is resolved — is answered as refused, never as done. Nothing
/// here answers a notification channel's configuration.</para>
/// </summary>
public interface IIncidentOperations
{
    /// <summary>One incident with its notes and where it was sent, or null when it is not the tenant's.</summary>
    Task<IncidentDetailView?> GetIncidentAsync(Guid tenantId, Guid incidentId, CancellationToken ct = default);

    /// <summary>The tenant's open incidents, grouped by cause.</summary>
    Task<IReadOnlyList<IncidentGroupView>> ListOpenGroupsAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>The alerting figures over the last <paramref name="windowDays"/> days.</summary>
    Task<IncidentChange<IncidentStatsView>> GetStatsAsync(Guid tenantId, int windowDays, CancellationToken ct = default);

    /// <summary>Acknowledges a firing incident in <paramref name="actor"/>'s name.</summary>
    Task<IncidentChange> AcknowledgeAsync(Guid tenantId, Guid incidentId, string actor, CancellationToken ct = default);

    /// <summary>Resolves an incident that is not resolved yet.</summary>
    Task<IncidentChange> ResolveAsync(Guid tenantId, Guid incidentId, string actor, CancellationToken ct = default);

    /// <summary>Acknowledges each firing incident named; refused whole when any is not the tenant's.</summary>
    Task<IncidentChange<IncidentBulkView>> AcknowledgeManyAsync(
        Guid tenantId, IReadOnlyList<Guid>? incidentIds, string actor, CancellationToken ct = default);

    /// <summary>Resolves each open incident named; refused whole when any is not the tenant's.</summary>
    Task<IncidentChange<IncidentBulkView>> ResolveManyAsync(
        Guid tenantId, IReadOnlyList<Guid>? incidentIds, string actor, CancellationToken ct = default);

    /// <summary>Hands an incident to somebody, by name or address.</summary>
    Task<IncidentChange> AssignAsync(Guid tenantId, Guid incidentId, string? assignee, CancellationToken ct = default);

    /// <summary>Adds a note to an incident in <paramref name="author"/>'s name.</summary>
    Task<IncidentChange> AddNoteAsync(Guid tenantId, Guid incidentId, string author, string? content, CancellationToken ct = default);

    /// <summary>Sends an incident to the tenant's channels again, as its routing rules choose.</summary>
    Task<IncidentChange<ReNotifyView>> ReNotifyAsync(Guid tenantId, Guid incidentId, CancellationToken ct = default);

    Task<IReadOnlyList<MaintenanceWindowView>> ListMaintenanceWindowsAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Schedules a maintenance window in <paramref name="actor"/>'s name.</summary>
    Task<IncidentChange<MaintenanceWindowView>> CreateMaintenanceWindowAsync(
        Guid tenantId, NewMaintenanceWindow window, string actor, CancellationToken ct = default);

    Task<IncidentChange> DeleteMaintenanceWindowAsync(Guid tenantId, Guid windowId, CancellationToken ct = default);

    /// <summary>The alerts a cluster's Alertmanager holds now.</summary>
    Task<IncidentChange<IReadOnlyList<FiringAlertView>>> ListAlertsAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default);

    /// <summary>The silences a cluster's Alertmanager holds now, expired ones among them.</summary>
    Task<IncidentChange<IReadOnlyList<SilenceView>>> ListSilencesAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default);

    /// <summary>Adds a silence to a cluster's Alertmanager in <paramref name="actor"/>'s name.</summary>
    Task<IncidentChange> CreateSilenceAsync(
        Guid tenantId, Guid clusterId, NewSilence silence, string actor, CancellationToken ct = default);

    /// <summary>
    /// Ends one of a cluster's Alertmanager silences now, as Alertmanager's own "Expire" does: the
    /// alerts it kept quiet come through again at once.
    /// </summary>
    Task<IncidentChange> ExpireSilenceAsync(Guid tenantId, Guid clusterId, Guid silenceId, CancellationToken ct = default);
}
