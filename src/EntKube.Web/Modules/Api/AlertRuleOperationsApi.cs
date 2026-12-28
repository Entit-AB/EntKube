using EntKube.Contracts.Telemetry;
using EntKube.Telemetry.LogPipelines;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Telemetry's implementation of <see cref="IAlertRuleOperations"/>: the Alerting tab's routing rules
/// and its telemetry alert rules, for a caller that has no page.
///
/// <para>The story: an agent tunes who hears about what. First we make sure what it names is the
/// tenant's — the rule it changes, the channel a rule sends to, the cluster a rule watches, the RUM site
/// a rule reads. A stranger's is "not found", and so is a channel one of the tenant's customers owns: a
/// tenant rule sending there would deliver the tenant's incidents to that customer. The services return
/// quietly for a rule that is not there, so without that read an agent would be told "done" for
/// something that did nothing.</para>
///
/// <para>Then we check the rule the way the tab's form does — a name of 1 to 200 characters, a priority
/// of 0 to 999, a channel unless the rule only suppresses, one of the form's severities, a log query
/// that parses — and only then does the service write. A rule a synthetic check or an objective owns is
/// changed on that check's or objective's page; here it is listed, and a change to it is refused.</para>
///
/// <para>Nothing here answers a notification channel's configuration: a rule's channel is told by its
/// name.</para>
/// </summary>
public sealed class AlertRuleOperationsApi(
    IDbContextFactory<TelemetryDbContext> dbFactory,
    AlertRoutingService routing,
    TelemetryAlertRuleService telemetryRules,
    RumSiteService rumSites) : IAlertRuleOperations
{
    /// <summary>The form's own limits, which are also the columns'.</summary>
    private const int MaxNameLength = 200;

    private const int MaxAlertNameLength = 200;

    private const int MaxNamespaceLength = 200;

    private const int MaxLabelKeyLength = 100;

    private const int MaxLabelValueLength = 200;

    private const int MaxPriority = 999;

    /// <summary>How far after the last rule the form puts a new one.</summary>
    private const int PriorityStep = 10;

    private const int MaxServiceLength = 200;

    private const int MaxMatchTextLength = 500;

    private const int MaxRunbookLength = 500;

    /// <summary>A day: a longer look-back is not an alert, it is a report.</summary>
    private const int MaxWindowMinutes = 1440;

    private const int DefaultWindowMinutes = 5;

    private const string DefaultSeverity = "warning";

    /// <summary>What the forms offer.</summary>
    private static readonly string[] Severities = ["critical", "warning", "info"];

    /// <summary>What the Rules tab offers: the kinds a check or an objective owns are made on their pages.</summary>
    private static readonly TelemetryAlertKind[] OwnKinds =
    [
        TelemetryAlertKind.TraceErrorRate, TelemetryAlertKind.TraceLatencyP95, TelemetryAlertKind.LogErrorRate,
        TelemetryAlertKind.LogQuery, TelemetryAlertKind.NewErrorIssues,
        TelemetryAlertKind.RumErrorRate, TelemetryAlertKind.RumLcpP75,
    ];

    // ── Routing rules: reading ──

    public async Task<IReadOnlyList<RoutingRuleView>> ListRoutingRulesAsync(Guid tenantId, CancellationToken ct = default)
    {
        // The service lists the tenant's rules in the order they are tried, each with its channel.
        List<AlertRoutingRule> rules = await routing.GetRulesAsync(tenantId, ct);

        return [.. rules.Select(RoutingView)];
    }

    public async Task<RoutingRuleView?> GetRoutingRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default)
    {
        AlertRoutingRule? rule = (await routing.GetRulesAsync(tenantId, ct)).FirstOrDefault(r => r.Id == ruleId);

        return rule is null ? null : RoutingView(rule);
    }

    // ── Routing rules: writing ──

    public async Task<IncidentChange<RoutingRuleView>> CreateRoutingRuleAsync(
        Guid tenantId, NewRoutingRule rule, CancellationToken ct = default)
    {
        // A new rule goes after the last one unless a priority is asked for, as the form puts it.

        List<AlertRoutingRule> existing = await routing.GetRulesAsync(tenantId, ct);
        int priority = rule.Priority
            ?? (existing.Count == 0 ? 0 : Math.Min(MaxPriority, existing.Max(r => r.Priority) + PriorityStep));

        IncidentChange<RoutingRuleView>? refused = await RefuseRoutingRuleAsync(tenantId, rule, priority, ct);

        if (refused is not null)
        {
            return refused;
        }

        // Checked, so the service writes it. A suppress rule sends nowhere, so its channel is dropped.

        Guid id = await routing.CreateRuleAsync(
            tenantId, rule.Name!.Trim(), priority, rule.SuppressIncident ? null : rule.ChannelId,
            rule.MatchAlertName, rule.MatchNamespace, rule.MatchSeverity, rule.MatchLabelKey, rule.MatchLabelValue,
            rule.SuppressIncident, rule.MatchClusterId, ct);

        // A new rule is on; the service has no way to be told otherwise, so it is switched off after.

        if (rule.IsEnabled == false)
        {
            await routing.UpdateRuleAsync(
                tenantId, id, rule.Name.Trim(), priority, rule.SuppressIncident ? null : rule.ChannelId,
                rule.MatchAlertName, rule.MatchNamespace, rule.MatchSeverity, rule.MatchLabelKey, rule.MatchLabelValue,
                isEnabled: false, rule.SuppressIncident, rule.MatchClusterId, ct);
        }

        return Answered(await GetRoutingRuleAsync(tenantId, id, ct));
    }

    public async Task<IncidentChange<RoutingRuleView>> UpdateRoutingRuleAsync(
        Guid tenantId, Guid ruleId, NewRoutingRule rule, CancellationToken ct = default)
    {
        // The rule must be the tenant's: the service would otherwise return as if it had changed it.

        RoutingRuleView? current = await GetRoutingRuleAsync(tenantId, ruleId, ct);

        if (current is null)
        {
            return IncidentChange<RoutingRuleView>.NotFound;
        }

        // The whole rule is replaced; a priority not given keeps the one it has.

        int priority = rule.Priority ?? current.Priority;
        IncidentChange<RoutingRuleView>? refused = await RefuseRoutingRuleAsync(tenantId, rule, priority, ct);

        if (refused is not null)
        {
            return refused;
        }

        await routing.UpdateRuleAsync(
            tenantId, ruleId, rule.Name!.Trim(), priority, rule.SuppressIncident ? null : rule.ChannelId,
            rule.MatchAlertName, rule.MatchNamespace, rule.MatchSeverity, rule.MatchLabelKey, rule.MatchLabelValue,
            rule.IsEnabled ?? true, rule.SuppressIncident, rule.MatchClusterId, ct);

        return Answered(await GetRoutingRuleAsync(tenantId, ruleId, ct));
    }

    public async Task<IncidentChange> DeleteRoutingRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default)
    {
        if (await GetRoutingRuleAsync(tenantId, ruleId, ct) is null)
        {
            return IncidentChange.NotFound;
        }

        await routing.DeleteRuleAsync(tenantId, ruleId, ct);
        return IncidentChange.Done;
    }

    // ── Routing rules: trying an alert ──

    public async Task<IncidentChange<RoutingMatchView>> MatchRoutingRuleAsync(
        Guid tenantId, RoutingMatchQuestion question, CancellationToken ct = default)
    {
        // An alert always has a name; the rest is what the alert might carry.

        if (string.IsNullOrWhiteSpace(question.AlertName))
        {
            return new IncidentChange<RoutingMatchView>(IncidentOutcome.Invalid, "`alertName` is the alert's name, and it is required.", null);
        }

        using TelemetryDbContext db = dbFactory.CreateDbContext();

        if (!await IsOurClusterAsync(db, tenantId, question.ClusterId, ct))
        {
            return IncidentChange<RoutingMatchView>.NotFound;
        }

        // The same question alert sync asks, so the answer is the one the alert would get. No labels
        // is none, and a rule that needs one does not match.

        Dictionary<string, string>? labels = question.Labels is { Count: > 0 }
            ? new Dictionary<string, string>(question.Labels)
            : null;

        AlertRoutingRule? matched = await routing.MatchAsync(
            tenantId, question.ClusterId, question.AlertName.Trim(), question.Severity?.Trim() ?? "",
            string.IsNullOrWhiteSpace(question.Namespace) ? null : question.Namespace.Trim(), labels, ct);

        return new IncidentChange<RoutingMatchView>(
            IncidentOutcome.Done, null, new RoutingMatchView(matched is null ? null : RoutingView(matched)));
    }

    // ── Telemetry alert rules: reading ──

    public async Task<IReadOnlyList<TelemetryRuleView>> ListTelemetryRulesAsync(Guid tenantId, CancellationToken ct = default)
    {
        List<TelemetryAlertRule> rules = await telemetryRules.ListAsync(tenantId, ct);

        return [.. rules.Select(TelemetryView)];
    }

    public async Task<TelemetryRuleView?> GetTelemetryRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default)
    {
        TelemetryAlertRule? rule = await FindTelemetryRuleAsync(tenantId, ruleId, ct);

        return rule is null ? null : TelemetryView(rule);
    }

    // ── Telemetry alert rules: writing ──

    public async Task<IncidentChange<TelemetryRuleView>> CreateTelemetryRuleAsync(
        Guid tenantId, NewTelemetryRule rule, CancellationToken ct = default)
    {
        (TelemetryAlertRule? checkedRule, IncidentChange<TelemetryRuleView>? refused) =
            await CheckTelemetryRuleAsync(tenantId, rule, ct);

        if (refused is not null)
        {
            return refused;
        }

        // An empty id is a new rule to the service, which files it under the tenant.

        string? problem = await telemetryRules.UpsertAsync(tenantId, checkedRule!, ct);

        if (problem is not null)
        {
            return new IncidentChange<TelemetryRuleView>(IncidentOutcome.NotFound, problem, null);
        }

        return AnsweredRule(await GetTelemetryRuleAsync(tenantId, checkedRule!.Id, ct));
    }

    public async Task<IncidentChange<TelemetryRuleView>> UpdateTelemetryRuleAsync(
        Guid tenantId, Guid ruleId, NewTelemetryRule rule, CancellationToken ct = default)
    {
        // The rule must be the tenant's, and its own: the service returns quietly for a rule that is
        // not there, and a check's or an objective's rule is theirs to change.

        TelemetryAlertRule? current = await FindTelemetryRuleAsync(tenantId, ruleId, ct);

        if (current is null)
        {
            return IncidentChange<TelemetryRuleView>.NotFound;
        }

        if (OwnerOf(current.Kind) is { } owner)
        {
            return new IncidentChange<TelemetryRuleView>(IncidentOutcome.Refused, Owned(owner), null);
        }

        (TelemetryAlertRule? checkedRule, IncidentChange<TelemetryRuleView>? refused) =
            await CheckTelemetryRuleAsync(tenantId, rule, ct);

        if (refused is not null)
        {
            return refused;
        }

        checkedRule!.Id = ruleId;
        string? problem = await telemetryRules.UpsertAsync(tenantId, checkedRule, ct);

        if (problem is not null)
        {
            return new IncidentChange<TelemetryRuleView>(IncidentOutcome.NotFound, problem, null);
        }

        return AnsweredRule(await GetTelemetryRuleAsync(tenantId, ruleId, ct));
    }

    public async Task<IncidentChange> SetTelemetryRuleEnabledAsync(
        Guid tenantId, Guid ruleId, bool enabled, CancellationToken ct = default)
    {
        IncidentChange? refused = await RefuseOwnedOrMissingAsync(tenantId, ruleId, ct);

        if (refused is not null)
        {
            return refused;
        }

        // Off also resolves the incidents the rule has open, or they would never get their all-clear.
        await telemetryRules.SetEnabledAsync(tenantId, ruleId, enabled, ct);
        return IncidentChange.Done;
    }

    public async Task<IncidentChange> DeleteTelemetryRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct = default)
    {
        IncidentChange? refused = await RefuseOwnedOrMissingAsync(tenantId, ruleId, ct);

        if (refused is not null)
        {
            return refused;
        }

        await telemetryRules.DeleteAsync(tenantId, ruleId, ct);
        return IncidentChange.Done;
    }

    // ── Checking a routing rule ──

    /// <summary>
    /// Why a routing rule cannot be written as asked, or null when it can. What the form would not send
    /// is invalid; a channel or cluster that is not the tenant's own is not found.
    /// </summary>
    private async Task<IncidentChange<RoutingRuleView>?> RefuseRoutingRuleAsync(
        Guid tenantId, NewRoutingRule rule, int priority, CancellationToken ct)
    {
        string? invalid = RoutingRuleProblem(rule, priority);

        if (invalid is not null)
        {
            return new IncidentChange<RoutingRuleView>(IncidentOutcome.Invalid, invalid, null);
        }

        using TelemetryDbContext db = dbFactory.CreateDbContext();

        // ⚠️ The tenant's OWN channel: a channel one of its customers owns carries the tenant's id too.
        bool ourChannel = rule.SuppressIncident
            || await db.NotificationChannels.AnyAsync(
                c => c.Id == rule.ChannelId && c.TenantId == tenantId && c.CustomerId == null, ct);

        if (!ourChannel || !await IsOurClusterAsync(db, tenantId, rule.MatchClusterId, ct))
        {
            return IncidentChange<RoutingRuleView>.NotFound;
        }

        return null;
    }

    /// <summary>What the Routing tab's form would refuse, said as the API's field names.</summary>
    private static string? RoutingRuleProblem(NewRoutingRule rule, int priority)
    {
        string name = rule.Name?.Trim() ?? "";

        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            return $"`name` is 1 to {MaxNameLength} characters.";
        }

        if (priority < 0 || priority > MaxPriority)
        {
            return $"`priority` is 0 to {MaxPriority}; lower is tried first.";
        }

        if (!rule.SuppressIncident && rule.ChannelId is null)
        {
            return "`channelId` names where a matching incident goes, unless `suppressIncident` drops it.";
        }

        if (!string.IsNullOrWhiteSpace(rule.MatchSeverity) && !Severities.Contains(rule.MatchSeverity.Trim()))
        {
            return "`matchSeverity` is critical, warning or info, or empty for any.";
        }

        if (string.IsNullOrWhiteSpace(rule.MatchLabelKey) && !string.IsNullOrWhiteSpace(rule.MatchLabelValue))
        {
            return "`matchLabelValue` needs `matchLabelKey`: the value is of a label.";
        }

        return TooLong(rule.MatchAlertName, MaxAlertNameLength, "matchAlertName")
            ?? TooLong(rule.MatchNamespace, MaxNamespaceLength, "matchNamespace")
            ?? TooLong(rule.MatchLabelKey, MaxLabelKeyLength, "matchLabelKey")
            ?? TooLong(rule.MatchLabelValue, MaxLabelValueLength, "matchLabelValue");
    }

    // ── Checking a telemetry alert rule ──

    /// <summary>
    /// The rule as it will be stored, or why it cannot be. What the form would not send is invalid; a
    /// cluster or RUM site that is not the tenant's is not found; a RUM site with no linked cluster is
    /// refused, because its incident would have nowhere to be filed.
    /// </summary>
    private async Task<(TelemetryAlertRule? Rule, IncidentChange<TelemetryRuleView>? Refused)> CheckTelemetryRuleAsync(
        Guid tenantId, NewTelemetryRule rule, CancellationToken ct)
    {
        string name = rule.Name?.Trim() ?? "";

        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            return Invalid($"`name` is 1 to {MaxNameLength} characters.");
        }

        if (!Enum.TryParse(rule.Kind?.Trim(), ignoreCase: true, out TelemetryAlertKind kind)
            || !Enum.IsDefined(kind) || int.TryParse(rule.Kind, out _))
        {
            return Invalid("`kind` is one of " + string.Join(", ", OwnKinds) + ".");
        }

        if (OwnerOf(kind) is { } owner)
        {
            return Invalid($"A {owner} rule is made by its {OwnerWord(owner)}, on that page, never as a rule of its own.");
        }

        string? problem = TelemetryRuleProblem(kind, rule);

        if (problem is not null)
        {
            return Invalid(problem);
        }

        // What it watches must be the tenant's. A RUM rule's incident is filed on the cluster its site
        // is linked to, as the form does, whatever cluster was asked for.

        bool isRum = kind is TelemetryAlertKind.RumErrorRate or TelemetryAlertKind.RumLcpP75;
        Guid? clusterId = rule.ClusterId;

        if (isRum)
        {
            RumSite? site = (await rumSites.ListAsync(tenantId, ct)).FirstOrDefault(s => s.Id == rule.SiteId);

            if (site is null)
            {
                return (null, IncidentChange<TelemetryRuleView>.NotFound);
            }

            if (site.ClusterId is not Guid siteCluster)
            {
                return (null, new IncidentChange<TelemetryRuleView>(IncidentOutcome.Refused,
                    "That RUM site has no cluster linked, so its incidents would have nowhere to be filed; link one on the RUM page first.", null));
            }

            clusterId = siteCluster;
        }
        else
        {
            using TelemetryDbContext db = dbFactory.CreateDbContext();

            if (!await IsOurClusterAsync(db, tenantId, clusterId, ct))
            {
                return (null, IncidentChange<TelemetryRuleView>.NotFound);
            }
        }

        TelemetryAlertRule stored = new TelemetryAlertRule
        {
            Name = name,
            Kind = kind,
            ClusterId = clusterId,
            SiteId = isRum ? rule.SiteId : null,
            Service = Trimmed(rule.Service),
            Namespace = Trimmed(rule.Namespace),
            MatchText = string.IsNullOrEmpty(rule.MatchText) ? null : rule.MatchText,
            Query = Trimmed(rule.Query),
            Threshold = rule.Threshold!.Value,
            WindowMinutes = rule.WindowMinutes ?? DefaultWindowMinutes,
            Severity = rule.Severity?.Trim() ?? DefaultSeverity,
            RunbookUrl = Trimmed(rule.RunbookUrl),
            IsEnabled = rule.IsEnabled ?? true,
        };

        return (stored, null);
    }

    /// <summary>What the Rules tab's form would refuse for a rule of this kind.</summary>
    private static string? TelemetryRuleProblem(TelemetryAlertKind kind, NewTelemetryRule rule)
    {
        if (kind is TelemetryAlertKind.TraceErrorRate or TelemetryAlertKind.TraceLatencyP95
            && string.IsNullOrWhiteSpace(rule.Service))
        {
            return "`service` is the traced service a trace rule watches, and it is required.";
        }

        if (kind == TelemetryAlertKind.LogQuery)
        {
            if (string.IsNullOrWhiteSpace(rule.Query))
            {
                return "`query` is the log query a LogQuery rule asks, and it is required.";
            }

            if (LogPipelineParser.Parse(rule.Query).Error is { } error)
            {
                return $"`query` does not parse: {error.Message}";
            }
        }

        if (kind is TelemetryAlertKind.RumErrorRate or TelemetryAlertKind.RumLcpP75 && rule.SiteId is null)
        {
            return "`siteId` is the RUM site a RUM rule reads, and it is required.";
        }

        if (rule.Threshold is not double threshold || double.IsNaN(threshold) || double.IsInfinity(threshold) || threshold < 0)
        {
            return "`threshold` is a number of 0 or more, in the kind's unit.";
        }

        int window = rule.WindowMinutes ?? DefaultWindowMinutes;

        if (window < 1 || window > MaxWindowMinutes)
        {
            return $"`windowMinutes` is 1 to {MaxWindowMinutes} (a day).";
        }

        if (rule.Severity is not null && !Severities.Contains(rule.Severity.Trim()))
        {
            return "`severity` is critical, warning or info.";
        }

        if (!string.IsNullOrWhiteSpace(rule.RunbookUrl)
            && (rule.RunbookUrl.Trim().Length > MaxRunbookLength
                || !Uri.TryCreate(rule.RunbookUrl.Trim(), UriKind.Absolute, out Uri? runbook)
                || runbook.Scheme is not ("https" or "http")))
        {
            return $"`runbookUrl` is a web address (http or https) of at most {MaxRunbookLength} characters.";
        }

        return TooLong(rule.Service, MaxServiceLength, "service")
            ?? TooLong(rule.Namespace, MaxNamespaceLength, "namespace")
            ?? TooLong(rule.MatchText, MaxMatchTextLength, "matchText")
            ?? TooLong(rule.Query, LogPipelineParser.MaxQueryLength, "query");
    }

    private static (TelemetryAlertRule?, IncidentChange<TelemetryRuleView>?) Invalid(string problem) =>
        (null, new IncidentChange<TelemetryRuleView>(IncidentOutcome.Invalid, problem, null));

    /// <summary>A missing rule is not found; one a check or an objective owns is refused.</summary>
    private async Task<IncidentChange?> RefuseOwnedOrMissingAsync(Guid tenantId, Guid ruleId, CancellationToken ct)
    {
        TelemetryAlertRule? rule = await FindTelemetryRuleAsync(tenantId, ruleId, ct);

        if (rule is null)
        {
            return IncidentChange.NotFound;
        }

        return OwnerOf(rule.Kind) is { } owner ? new IncidentChange(IncidentOutcome.Refused, Owned(owner)) : null;
    }

    private async Task<TelemetryAlertRule?> FindTelemetryRuleAsync(Guid tenantId, Guid ruleId, CancellationToken ct) =>
        (await telemetryRules.ListAsync(tenantId, ct)).FirstOrDefault(r => r.Id == ruleId);

    /// <summary>"SyntheticCheck" or "SloBudget" for a kind a check or an objective owns; null for the tenant's own.</summary>
    private static string? OwnerOf(TelemetryAlertKind kind) =>
        kind is TelemetryAlertKind.SyntheticCheck or TelemetryAlertKind.SloBudget ? kind.ToString() : null;

    private static string OwnerWord(string owner) => owner == nameof(TelemetryAlertKind.SyntheticCheck) ? "synthetic check" : "objective";

    private static string Owned(string owner) =>
        $"That rule belongs to its {OwnerWord(owner)}; change it on the {OwnerWord(owner)}'s page.";

    // ── Shared ──

    /// <summary>No cluster means every one of the tenant's, which is always allowed.</summary>
    private static async Task<bool> IsOurClusterAsync(TelemetryDbContext db, Guid tenantId, Guid? clusterId, CancellationToken ct) =>
        clusterId is not Guid id || await db.KubernetesClusters.AnyAsync(c => c.Id == id && c.TenantId == tenantId, ct);

    private static string? TooLong(string? value, int max, string field) =>
        value is not null && value.Trim().Length > max ? $"`{field}` is at most {max} characters." : null;

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IncidentChange<RoutingRuleView> Answered(RoutingRuleView? rule) =>
        rule is null ? IncidentChange<RoutingRuleView>.NotFound : new IncidentChange<RoutingRuleView>(IncidentOutcome.Done, null, rule);

    private static IncidentChange<TelemetryRuleView> AnsweredRule(TelemetryRuleView? rule) =>
        rule is null ? IncidentChange<TelemetryRuleView>.NotFound : new IncidentChange<TelemetryRuleView>(IncidentOutcome.Done, null, rule);

    private static RoutingRuleView RoutingView(AlertRoutingRule rule) => new RoutingRuleView(
        rule.Id, rule.Name, rule.Priority, rule.IsEnabled, rule.SuppressIncident,
        rule.ChannelId, rule.Channel?.Name,
        rule.MatchAlertName, rule.MatchSeverity, rule.MatchNamespace, rule.MatchLabelKey, rule.MatchLabelValue,
        rule.MatchClusterId);

    private static TelemetryRuleView TelemetryView(TelemetryAlertRule rule) => new TelemetryRuleView(
        rule.Id, rule.Name, rule.Kind.ToString(), rule.IsEnabled, rule.ClusterId, rule.SiteId,
        rule.Service, rule.Namespace, rule.MatchText, rule.Query, rule.Threshold, rule.WindowMinutes, rule.Severity,
        rule.RunbookUrl, OwnerOf(rule.Kind), rule.CreatedAt, rule.UpdatedAt);
}
