using System.Text.Json;
using System.Text.RegularExpressions;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;
using ContractIncidentStatus = EntKube.Contracts.Telemetry.IncidentStatus;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Telemetry's implementation of <see cref="IIncidentOperations"/>: the Incidents page, the
/// Maintenance tab and an Alerts tab's silences, for a caller that has no page.
///
/// <para>The story: an agent on call asks for something done about an incident. First we make sure
/// the incident is the tenant's — it has no tenant of its own, so that is asked through its cluster —
/// and read where it stands. <see cref="IncidentService"/> returns quietly when an incident is
/// missing or already in the state asked for, so without that read an agent would be told "done"
/// for something that did nothing. A stranger's incident is "not found"; one that is already
/// acknowledged, or already resolved, is a clash, said in words.</para>
///
/// <para>Then we check the request the way the page's form does: a note of at most 2,000
/// characters, an assignee of at most 200, a window that ends after it starts, a silence with a
/// matcher, a comment and at most a week. A maintenance window or a silence on a cluster that is not
/// the tenant's is "not found" before the service is asked. Only then does the service act, and if
/// the cluster or its Alertmanager refuses, the refusal comes back with its reason.</para>
///
/// <para>Nothing here answers a notification channel's configuration: a delivery is told by the
/// channel's name and type, and anything from the configuration that turns up in a delivery's error
/// is taken out of it first.</para>
/// </summary>
public sealed partial class IncidentOperationsApi(
    IDbContextFactory<TelemetryDbContext> dbFactory,
    IncidentService incidents,
    IncidentCorrelationService correlation,
    NotificationService notifications,
    PrometheusService prometheus,
    EntKube.Contracts.Catalog.ICatalogApi catalog) : IIncidentOperations
{
    /// <summary>The page's own limits.</summary>
    private const int MaxAssigneeLength = 200;

    private const int MaxNoteLength = 2000;

    private const int MaxTitleLength = 200;

    private const int MaxDescriptionLength = 2000;

    private const int MaxSilenceCommentLength = 500;

    /// <summary>A week: the longest the Alerts tab offers.</summary>
    private const int MaxSilenceHours = 168;

    /// <summary>What the Alerts tab picks when nobody says.</summary>
    private const int DefaultSilenceHours = 2;

    /// <summary>The page sends one; more than this is not a silence anyone writes by hand.</summary>
    private const int MaxMatchers = 10;

    private const int MaxMatcherValueLength = 500;

    /// <summary>The longest window the analytics tab offers.</summary>
    private const int MaxStatsWindowDays = 90;

    /// <summary>More than any storm the Incidents page groups; a list longer than this is refused, not cut.</summary>
    private const int MaxIncidentsAtOnce = 1000;

    /// <summary>Shorter values in a channel's configuration ("true", "Slack") are not secrets, and replacing them would garble an error.</summary>
    private const int MinimumSecretLength = 6;

    /// <summary>A word of a value, or a part of an address's path, shorter than this is not taken for a token.</summary>
    private const int MinimumPartLength = 8;

    private const string Redacted = "[redacted]";

    // ── Reading ──

    public async Task<IncidentDetailView?> GetIncidentAsync(Guid tenantId, Guid incidentId, CancellationToken ct = default)
    {
        // The service asks through the incident's cluster, so another tenant's incident is not found.
        Data.AlertIncident? incident = await incidents.GetByIdAsync(tenantId, incidentId, ct);

        if (incident is null)
        {
            return null;
        }

        // Where it was sent, the latest thirty, each told by its channel's name and type. The
        // channel's configuration is read only to take its secrets out of an error message.
        List<Data.NotificationDelivery> deliveries = await incidents.GetDeliveriesAsync(tenantId, incidentId, ct);

        return new IncidentDetailView(
            incident.Id,
            incident.ClusterId,
            incident.Cluster.Name,
            incident.AlertName,
            incident.Severity,
            incident.Summary,
            incident.Description,
            string.IsNullOrWhiteSpace(incident.RunbookUrl) ? null : incident.RunbookUrl,
            LabelsOf(incident.LabelsJson),
            StatusOf(incident.Status),
            incident.StartsAt,
            incident.EndsAt,
            incident.AcknowledgedBy,
            incident.AcknowledgedAt,
            incident.ResolvedAt,
            incident.AssignedTo,
            incident.AssignedAt,
            incident.EscalatedAt,
            [.. incident.Notes.OrderBy(n => n.CreatedAt).Select(n => new IncidentNoteView(n.Id, n.Author, n.Content, n.CreatedAt))],
            [.. deliveries.Select(DeliveryView)]);
    }

    public async Task<IReadOnlyList<IncidentGroupView>> ListOpenGroupsAsync(Guid tenantId, CancellationToken ct = default)
    {
        List<IncidentGroup> groups = await correlation.GetActiveGroupsForTenantAsync(tenantId, ct);

        return [.. groups.Select(g => new IncidentGroupView(
            g.Key, g.AlertName, g.ClusterId, g.ClusterName, g.EnvironmentId, g.EnvironmentName, g.Severity, g.Count,
            g.EarliestStartsAt, g.LatestStartsAt, g.Namespaces, g.IncidentIds, g.LeadIncidentId, g.AnyAcknowledged,
            g.Summary, g.RunbookUrl))];
    }

    public async Task<IncidentChange<IncidentStatsView>> GetStatsAsync(Guid tenantId, int windowDays, CancellationToken ct = default)
    {
        if (windowDays < 1 || windowDays > MaxStatsWindowDays)
        {
            return new IncidentChange<IncidentStatsView>(IncidentOutcome.Invalid,
                $"windowDays is 1 to {MaxStatsWindowDays}; the analytics tab offers 7, 30 and 90.", null);
        }

        // The three figures the analytics tab shows over the same window.
        AlertStats stats = await incidents.GetStatsForTenantAsync(tenantId, windowDays, ct);
        List<AlertFrequency> topAlerts = await incidents.GetTopAlertsAsync(tenantId, windowDays, ct: ct);
        List<AlertFrequency> byCluster = await incidents.GetAlertsByClusterAsync(tenantId, windowDays, ct);

        return new IncidentChange<IncidentStatsView>(IncidentOutcome.Done, null, new IncidentStatsView(
            stats.WindowDays, stats.Total, stats.Open, stats.Active, stats.Acknowledged, stats.Resolved, stats.Critical,
            stats.Warning, stats.MttrMinutes, stats.MttaMinutes,
            [.. stats.Daily.Select(d => new DailyIncidentCountView(d.Date, d.Count))],
            [.. topAlerts.Select(Frequency)],
            [.. byCluster.Select(Frequency)]));
    }

    // ── Working one incident ──

    public async Task<IncidentChange> AcknowledgeAsync(Guid tenantId, Guid incidentId, string actor, CancellationToken ct = default)
    {
        Data.IncidentStatus? status = await StatusAsync(tenantId, incidentId, ct);

        if (status is null)
        {
            return IncidentChange.NotFound;
        }

        // Only a firing incident is acknowledged. The service would quietly do nothing for the
        // others, so the caller is told why instead.
        if (status != Data.IncidentStatus.Active)
        {
            return new IncidentChange(IncidentOutcome.Refused,
                $"The incident is {status}, not firing: only a firing (Active) incident can be acknowledged.");
        }

        await incidents.AcknowledgeAsync(tenantId, incidentId, actor, ct);

        return IncidentChange.Done;
    }

    public async Task<IncidentChange> ResolveAsync(Guid tenantId, Guid incidentId, string actor, CancellationToken ct = default)
    {
        Data.IncidentStatus? status = await StatusAsync(tenantId, incidentId, ct);

        if (status is null)
        {
            return IncidentChange.NotFound;
        }

        if (status == Data.IncidentStatus.Resolved)
        {
            return new IncidentChange(IncidentOutcome.Refused, "The incident is already resolved.");
        }

        // The service records when, not who: an incident has no field for who resolved it.
        await incidents.ResolveAsync(tenantId, incidentId, actor, ct);

        return IncidentChange.Done;
    }

    public async Task<IncidentChange> AssignAsync(Guid tenantId, Guid incidentId, string? assignee, CancellationToken ct = default)
    {
        string name = assignee?.Trim() ?? "";

        if (name.Length == 0)
        {
            return new IncidentChange(IncidentOutcome.Invalid, "Name an assignee: a person's name or address.");
        }

        if (name.Length > MaxAssigneeLength)
        {
            return new IncidentChange(IncidentOutcome.Invalid, $"An assignee is at most {MaxAssigneeLength} characters.");
        }

        // Any incident can be handed on, resolved ones included, as on the page.
        if (await StatusAsync(tenantId, incidentId, ct) is null)
        {
            return IncidentChange.NotFound;
        }

        await incidents.AssignAsync(tenantId, incidentId, name, ct);

        return IncidentChange.Done;
    }

    public async Task<IncidentChange> AddNoteAsync(
        Guid tenantId, Guid incidentId, string author, string? content, CancellationToken ct = default)
    {
        string text = content?.Trim() ?? "";

        if (text.Length == 0)
        {
            return new IncidentChange(IncidentOutcome.Invalid, "A note cannot be empty.");
        }

        if (text.Length > MaxNoteLength)
        {
            return new IncidentChange(IncidentOutcome.Invalid, $"A note is at most {MaxNoteLength} characters.");
        }

        if (await StatusAsync(tenantId, incidentId, ct) is null)
        {
            return IncidentChange.NotFound;
        }

        await incidents.AddNoteAsync(tenantId, incidentId, author, text, ct);

        return IncidentChange.Done;
    }

    public async Task<IncidentChange<ReNotifyView>> ReNotifyAsync(Guid tenantId, Guid incidentId, CancellationToken ct = default)
    {
        if (await StatusAsync(tenantId, incidentId, ct) is null)
        {
            return IncidentChange<ReNotifyView>.NotFound;
        }

        // The tenant's switched-on channels, as its routing rules choose. The answer is how many
        // really took it: none is an answer, not a failure, and a channel that could not be
        // reached is not counted — its delivery records the failure, which GetIncidentAsync shows.
        int channels = await notifications.ReNotifyAsync(incidentId, tenantId, ct);

        return new IncidentChange<ReNotifyView>(IncidentOutcome.Done, null, new ReNotifyView(channels));
    }

    // ── Working many ──

    public Task<IncidentChange<IncidentBulkView>> AcknowledgeManyAsync(
        Guid tenantId, IReadOnlyList<Guid>? incidentIds, string actor, CancellationToken ct = default) =>
        ActOnManyAsync(tenantId, incidentIds,
            status => status == Data.IncidentStatus.Active,
            ids => incidents.BulkAcknowledgeAsync(tenantId, ids, actor, ct),
            ct);

    public Task<IncidentChange<IncidentBulkView>> ResolveManyAsync(
        Guid tenantId, IReadOnlyList<Guid>? incidentIds, string actor, CancellationToken ct = default) =>
        ActOnManyAsync(tenantId, incidentIds,
            status => status != Data.IncidentStatus.Resolved,
            ids => incidents.BulkResolveAsync(tenantId, ids, ct),
            ct);

    /// <summary>
    /// Acting on a list. Every incident named must be the tenant's, or the whole list is refused as
    /// not found and nothing is done: an agent that got one id wrong — or was handed another
    /// tenant's — should find out, not have the rest acted on behind its back, and the refusal names
    /// none of them, so it cannot be used to learn which exist. The incidents already as asked are
    /// left alone and named as unchanged.
    /// </summary>
    private async Task<IncidentChange<IncidentBulkView>> ActOnManyAsync(
        Guid tenantId, IReadOnlyList<Guid>? incidentIds, Func<Data.IncidentStatus, bool> applies,
        Func<List<Guid>, Task> act, CancellationToken ct)
    {
        List<Guid> ids = [.. (incidentIds ?? []).Distinct()];

        if (ids.Count == 0)
        {
            return new IncidentChange<IncidentBulkView>(IncidentOutcome.Invalid, "Name at least one incident in `ids`.", null);
        }

        if (ids.Count > MaxIncidentsAtOnce)
        {
            return new IncidentChange<IncidentBulkView>(IncidentOutcome.Invalid,
                $"At most {MaxIncidentsAtOnce} incidents at once.", null);
        }

        Dictionary<Guid, Data.IncidentStatus> statuses = await StatusesAsync(tenantId, ids, ct);

        if (statuses.Count != ids.Count)
        {
            return IncidentChange<IncidentBulkView>.NotFound;
        }

        List<Guid> changed = [.. ids.Where(id => applies(statuses[id]))];
        List<Guid> unchanged = [.. ids.Where(id => !applies(statuses[id]))];

        if (changed.Count > 0)
        {
            await act(changed);
        }

        return new IncidentChange<IncidentBulkView>(IncidentOutcome.Done, null, new IncidentBulkView(changed, unchanged));
    }

    // ── Maintenance windows ──

    public async Task<IReadOnlyList<MaintenanceWindowView>> ListMaintenanceWindowsAsync(Guid tenantId, CancellationToken ct = default)
    {
        List<Data.MaintenanceWindow> windows = await incidents.GetMaintenanceWindowsAsync(tenantId, ct);

        return [.. windows.Select(WindowView)];
    }

    public async Task<IncidentChange<MaintenanceWindowView>> CreateMaintenanceWindowAsync(
        Guid tenantId, NewMaintenanceWindow window, string actor, CancellationToken ct = default)
    {
        // The form's rules: a title, an optional description, a start and an end after it, a kind
        // it offers, and an announcement no later than the start.
        string title = window.Title?.Trim() ?? "";
        string? description = string.IsNullOrWhiteSpace(window.Description) ? null : window.Description.Trim();

        if (title.Length == 0 || title.Length > MaxTitleLength)
        {
            return Invalid<MaintenanceWindowView>($"A window needs a title of 1 to {MaxTitleLength} characters.");
        }

        if (description?.Length > MaxDescriptionLength)
        {
            return Invalid<MaintenanceWindowView>($"A description is at most {MaxDescriptionLength} characters.");
        }

        if (window.StartsAt is not { } startsAt || window.EndsAt is not { } endsAt)
        {
            return Invalid<MaintenanceWindowView>("A window needs `startsAt` and `endsAt`.");
        }

        DateTime start = Utc(startsAt);
        DateTime end = Utc(endsAt);
        DateTime? announced = window.AnnouncedAt is { } announcedAt ? Utc(announcedAt) : null;

        if (end <= start)
        {
            return Invalid<MaintenanceWindowView>("The end must be after the start.");
        }

        if (announced > start)
        {
            return Invalid<MaintenanceWindowView>("The announcement cannot be after the maintenance starts.");
        }

        if (!TryKind(window.Kind, out Data.MaintenanceKind kind))
        {
            return Invalid<MaintenanceWindowView>("`kind` is Planned or Emergency.");
        }

        // A window on a cluster that is not the tenant's would quiet nothing, ours or theirs, and
        // would put that cluster's name on our maintenance list; the service refuses it too. It is
        // answered as the cluster not being found, the same as a cluster that does not exist.
        if (window.ClusterId is { } clusterId && !await IsTenantsClusterAsync(tenantId, clusterId, ct))
        {
            return IncidentChange<MaintenanceWindowView>.NotFound;
        }

        // The service records the window and says nothing back, so we note which windows were there
        // before and answer the one that was not: a person may already have scheduled one with the
        // same title and times.
        HashSet<Guid> before = [.. (await incidents.GetMaintenanceWindowsAsync(tenantId, ct)).Select(w => w.Id)];

        await incidents.CreateMaintenanceWindowAsync(
            tenantId, title, description, window.ClusterId, start, end, actor, kind, announced, ct);

        Data.MaintenanceWindow? made = (await incidents.GetMaintenanceWindowsAsync(tenantId, ct))
            .Where(w => !before.Contains(w.Id) && w.Title == title && w.CreatedBy == actor && w.ClusterId == window.ClusterId)
            .OrderByDescending(w => w.CreatedAt)
            .FirstOrDefault();

        return made is null
            ? new IncidentChange<MaintenanceWindowView>(IncidentOutcome.Failed,
                "The window was recorded but could not be read back; list the maintenance windows to find it.", null)
            : new IncidentChange<MaintenanceWindowView>(IncidentOutcome.Done, null, WindowView(made));
    }

    public async Task<IncidentChange> DeleteMaintenanceWindowAsync(Guid tenantId, Guid windowId, CancellationToken ct = default)
    {
        // The service deletes quietly or not at all; asked first, a window that is not the tenant's,
        // or is already gone, is not found.
        List<Data.MaintenanceWindow> windows = await incidents.GetMaintenanceWindowsAsync(tenantId, ct);

        if (!windows.Any(w => w.Id == windowId))
        {
            return IncidentChange.NotFound;
        }

        await incidents.DeleteMaintenanceWindowAsync(tenantId, windowId, ct);

        return IncidentChange.Done;
    }

    // ── A cluster's Alertmanager ──

    public async Task<IncidentChange<IReadOnlyList<FiringAlertView>>> ListAlertsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        if (await WhyNoAlertmanagerAsync(tenantId, clusterId, ct) is { } refused)
        {
            return new IncidentChange<IReadOnlyList<FiringAlertView>>(refused.Outcome, refused.Refusal, null);
        }

        KubernetesOperationResult<List<AlertInfo>> result = await prometheus.GetAlertsAsync(tenantId, clusterId, ct);

        if (!result.IsSuccess)
        {
            return new IncidentChange<IReadOnlyList<FiringAlertView>>(IncidentOutcome.Failed, result.Error, null);
        }

        return new IncidentChange<IReadOnlyList<FiringAlertView>>(IncidentOutcome.Done, null, [.. (result.Data ?? []).Select(a =>
            new FiringAlertView(a.Name, a.Severity, a.Summary, a.Description, a.State, a.Fingerprint, a.RunbookUrl,
                a.StartsAt, a.EndsAt, a.Labels))]);
    }

    public async Task<IncidentChange<IReadOnlyList<SilenceView>>> ListSilencesAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        if (await WhyNoAlertmanagerAsync(tenantId, clusterId, ct) is { } refused)
        {
            return new IncidentChange<IReadOnlyList<SilenceView>>(refused.Outcome, refused.Refusal, null);
        }

        KubernetesOperationResult<List<SilenceInfo>> result = await prometheus.GetSilencesAsync(tenantId, clusterId, ct);

        if (!result.IsSuccess)
        {
            return new IncidentChange<IReadOnlyList<SilenceView>>(IncidentOutcome.Failed, result.Error, null);
        }

        return new IncidentChange<IReadOnlyList<SilenceView>>(IncidentOutcome.Done, null, [.. (result.Data ?? []).Select(s =>
            new SilenceView(s.Id, s.State, s.Comment, s.CreatedBy, s.StartsAt, s.EndsAt,
                [.. s.Matchers.Select(m => new SilenceMatcherView(m.Name, m.Value, m.IsRegex, m.IsEqual))]))]);
    }

    public async Task<IncidentChange> CreateSilenceAsync(
        Guid tenantId, Guid clusterId, NewSilence silence, string actor, CancellationToken ct = default)
    {
        // What the Alerts tab sends: label=value matchers, an hour count it offers, and a comment.
        // Only exact matches, as there: a regular expression or a "not equal" can silence far more
        // than the person writing it meant, and the page offers neither.
        IReadOnlyList<NewSilenceMatcher> asked = silence.Matchers ?? [];

        if (asked.Count == 0 || asked.Count > MaxMatchers)
        {
            return new IncidentChange(IncidentOutcome.Invalid,
                $"A silence needs 1 to {MaxMatchers} matchers, each a label and the value it must have.");
        }

        List<SilenceMatcher> matchers = [];

        foreach (NewSilenceMatcher matcher in asked)
        {
            string name = matcher.Name?.Trim() ?? "";
            string value = matcher.Value?.Trim() ?? "";

            if (!LabelName().IsMatch(name))
            {
                return new IncidentChange(IncidentOutcome.Invalid,
                    $"'{name}' is not a label name: letters, digits and underscores, not starting with a digit.");
            }

            // An empty value would match every alert without the label, and Alertmanager refuses a
            // silence whose matchers all match nothing in particular.
            if (value.Length == 0 || value.Length > MaxMatcherValueLength)
            {
                return new IncidentChange(IncidentOutcome.Invalid,
                    $"The value for '{name}' must be 1 to {MaxMatcherValueLength} characters.");
            }

            matchers.Add(new SilenceMatcher { Name = name, Value = value, IsEqual = true, IsRegex = false });
        }

        int hours = silence.DurationHours ?? DefaultSilenceHours;

        if (hours < 1 || hours > MaxSilenceHours)
        {
            return new IncidentChange(IncidentOutcome.Invalid, $"`durationHours` is 1 to {MaxSilenceHours} (a week).");
        }

        string comment = silence.Comment?.Trim() ?? "";

        if (comment.Length == 0 || comment.Length > MaxSilenceCommentLength)
        {
            return new IncidentChange(IncidentOutcome.Invalid,
                $"A silence needs a comment saying why, of at most {MaxSilenceCommentLength} characters.");
        }

        if (await WhyNoAlertmanagerAsync(tenantId, clusterId, ct) is { } refused)
        {
            return refused;
        }

        KubernetesOperationResult result = await prometheus.CreateSilenceAsync(
            tenantId, clusterId, comment, actor, TimeSpan.FromHours(hours), matchers, ct);

        return result.IsSuccess ? IncidentChange.Done : new IncidentChange(IncidentOutcome.Failed, result.Error);
    }

    // ── Helpers ──

    /// <summary>
    /// Null when the cluster is the tenant's and runs Prometheus; otherwise why it cannot be asked:
    /// not found for another tenant's, a clash for one with no Alertmanager.
    /// </summary>
    private async Task<IncidentChange?> WhyNoAlertmanagerAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        if (!await IsTenantsClusterAsync(tenantId, clusterId, ct))
        {
            return IncidentChange.NotFound;
        }

        if (await catalog.FindPrometheusAsync(tenantId, clusterId, ct) is null)
        {
            return new IncidentChange(IncidentOutcome.Refused,
                "The cluster runs no Prometheus (kube-prometheus-stack), so it has no Alertmanager to ask.");
        }

        return null;
    }

    private async Task<bool> IsTenantsClusterAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        await using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.KubernetesClusters.AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>Where one incident stands, or null when it is not the tenant's.</summary>
    private async Task<Data.IncidentStatus?> StatusAsync(Guid tenantId, Guid incidentId, CancellationToken ct)
    {
        Dictionary<Guid, Data.IncidentStatus> statuses = await StatusesAsync(tenantId, [incidentId], ct);

        return statuses.TryGetValue(incidentId, out Data.IncidentStatus status) ? status : null;
    }

    /// <summary>
    /// Where each named incident stands, for those that are the tenant's. An incident carries no
    /// tenant, so the question goes through its cluster, as everywhere else.
    /// </summary>
    private async Task<Dictionary<Guid, Data.IncidentStatus>> StatusesAsync(
        Guid tenantId, IReadOnlyCollection<Guid> incidentIds, CancellationToken ct)
    {
        await using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // The entity's own enum is selected, not a cast of it: the status is stored as text.
        List<IncidentState> states = await db.AlertIncidents.AsNoTracking()
            .Where(i => incidentIds.Contains(i.Id) && i.Cluster.TenantId == tenantId)
            .Select(i => new IncidentState(i.Id, i.Status))
            .ToListAsync(ct);

        return states.ToDictionary(s => s.Id, s => s.Status);
    }

    private sealed record IncidentState(Guid Id, Data.IncidentStatus Status);

    /// <summary>By name, so a member added to one enum and not the other fails loudly rather than shifting.</summary>
    private static ContractIncidentStatus StatusOf(Data.IncidentStatus status) =>
        Enum.Parse<ContractIncidentStatus>(status.ToString());

    private static AlertFrequencyView Frequency(AlertFrequency f) => new(f.Name, f.Severity, f.Count);

    private static MaintenanceWindowView WindowView(Data.MaintenanceWindow w) => new(
        w.Id, w.Title, w.Description, w.ClusterId, w.Cluster?.Name, w.StartsAt, w.EndsAt, w.Kind.ToString(),
        w.AnnouncedAt, w.CreatedBy, w.CreatedAt);

    /// <summary>
    /// A delivery as it may be answered: the channel by name and type, never its configuration —
    /// and its error with anything from that configuration taken out, because an HTTP failure can
    /// repeat the address it was sent to and a receiver's refusal can echo a header back.
    /// </summary>
    private static IncidentDeliveryView DeliveryView(Data.NotificationDelivery d) => new(
        d.Id, d.Channel.Name, d.Channel.Type.ToString(), d.IsFiring, d.Success,
        WithoutSecrets(d.Error, d.Channel.ConfigurationJson), d.SentAt);

    private static string? WithoutSecrets(string? error, string configurationJson)
    {
        if (string.IsNullOrEmpty(error))
        {
            return error;
        }

        // Longest first, so a whole URL goes before the token inside it and leaves no tail behind.
        foreach (string secret in SecretsIn(configurationJson).Distinct().OrderByDescending(s => s.Length))
        {
            error = error.Replace(secret, Redacted, StringComparison.Ordinal);
        }

        return error;
    }

    /// <summary>
    /// Every string in a channel's configuration that could be a secret: each value whole, each
    /// word of it (a header's "Bearer x" carries its token as the second), and for an address its
    /// path and each part of the path, where webhook services put their tokens.
    /// </summary>
    private static IEnumerable<string> SecretsIn(string configurationJson)
    {
        List<string> values = [];

        try
        {
            using JsonDocument document = JsonDocument.Parse(configurationJson);
            CollectStrings(document.RootElement, values);
        }
        catch (JsonException)
        {
            // A configuration that is not JSON is taken out whole.
            values.Add(configurationJson);
        }

        foreach (string value in values)
        {
            yield return value;

            // A word or a part of a path short enough to be ordinary ("Bearer", "hooks") is left be.
            foreach (string word in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Length >= MinimumPartLength)
                {
                    yield return word;
                }
            }

            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? address) && address.PathAndQuery.Length > 1)
            {
                yield return address.PathAndQuery;

                foreach (string part in address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Length >= MinimumPartLength)
                    {
                        yield return part;
                    }
                }
            }
        }
    }

    private static void CollectStrings(JsonElement element, List<string> values)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            string? value = element.GetString();

            if (value is { Length: >= MinimumSecretLength })
            {
                values.Add(value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                CollectStrings(property.Value, values);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                CollectStrings(item, values);
            }
        }
    }

    /// <summary>The alert's labels, or none when Alertmanager sent something that is not a flat object of strings.</summary>
    private static IReadOnlyDictionary<string, string> LabelsOf(string labelsJson)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(labelsJson);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new Dictionary<string, string>();
            }

            // Written one by one, so a label sent twice keeps its last value rather than throwing.
            Dictionary<string, string> labels = [];

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    labels[property.Name] = property.Value.GetString() ?? "";
                }
            }

            return labels;
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>A time without an offset is read as UTC; one with an offset is turned into UTC.</summary>
    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>Planned when not given; a number is refused, as TryParse alone would take "1".</summary>
    private static bool TryKind(string? kind, out Data.MaintenanceKind parsed)
    {
        parsed = Data.MaintenanceKind.Planned;

        if (string.IsNullOrWhiteSpace(kind))
        {
            return true;
        }

        return !kind.Trim().All(char.IsDigit)
            && !kind.Trim().StartsWith('-')
            && Enum.TryParse(kind.Trim(), ignoreCase: true, out parsed)
            && Enum.IsDefined(parsed);
    }

    private static IncidentChange<T> Invalid<T>(string why) where T : class => new(IncidentOutcome.Invalid, why, null);

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$")]
    private static partial Regex LabelName();
}
