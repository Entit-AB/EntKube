using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>CRUD for tenant-scoped native telemetry alert rules (used by the rule-authoring UI).</summary>
public class TelemetryAlertRuleService(IDbContextFactory<TelemetryDbContext> dbFactory)
{
    public async Task<List<TelemetryAlertRule>> ListAsync(Guid tenantId, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        return await db.TelemetryAlertRules
            .Where(r => r.TenantId == tenantId)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
    }

    /// <summary>Inserts a new rule (Id empty) or updates an existing one.</summary>
    /// <param name="tenantId">
    /// Whose rule. An alert rule decides what fires an incident — the threshold, the window,
    /// the severity, the text it matches, the cluster or site it watches — so editing
    /// somebody else's changes when they get paged, and clearing IsEnabled stops them being
    /// paged at all.
    ///
    /// <para>⚠️ This summary used to end "enforces tenant ownership", and the predicate was
    /// <c>r.Id == rule.Id &amp;&amp; r.TenantId == rule.TenantId</c> — both sides off the
    /// caller's own entity, so it asked whether the caller agreed with itself and could not
    /// fail. A comment claiming a guarantee the code does not make is worse than no comment:
    /// it tells the next reader not to look.</para>
    /// </param>
    /// <returns>The problem, for the person saving, or null when the rule was saved.</returns>
    public async Task<string?> UpsertAsync(
        Guid tenantId, TelemetryAlertRule rule, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        DateTime now = DateTime.UtcNow;

        // A rule may only watch one of this tenant's own clusters. The page offers nothing else,
        // but the cluster comes back from the browser, and a firing rule files its incident on
        // whatever cluster it names: a stranger's would put our rule name and runbook link in
        // their incident list and their escalations. That holds for every kind, including the
        // objective- and check-owned kinds the page never offers. No cluster means "every one
        // of ours", which the evaluator works out for itself.
        if (rule.ClusterId is Guid clusterId
            && !await db.KubernetesClusters.AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct))
        {
            return "Choose one of this tenant's clusters.";
        }

        // Keep fields within the AlertIncident column caps they flow into, so a firing rule can never
        // produce an incident that overflows and rolls back the evaluator's batch save.
        rule.Name = Cap(rule.Name, 200);
        rule.Severity = Cap(rule.Severity, 20);
        rule.RunbookUrl = rule.RunbookUrl is null ? null : Cap(rule.RunbookUrl, 500);

        if (rule.Id == Guid.Empty)
        {
            rule.Id = Guid.NewGuid();
            // The entity's own TenantId is a claim; the row is filed under the parameter.
            rule.TenantId = tenantId;
            rule.CreatedAt = now;
            rule.UpdatedAt = now;
            db.TelemetryAlertRules.Add(rule);
        }
        else
        {
            TelemetryAlertRule? existing = await db.TelemetryAlertRules
                .FirstOrDefaultAsync(r => r.Id == rule.Id && r.TenantId == tenantId, ct);
            if (existing is null) return null;

            existing.Name = rule.Name;
            existing.ClusterId = rule.ClusterId;
            existing.SiteId = rule.SiteId;
            existing.Kind = rule.Kind;
            existing.Service = rule.Service;
            existing.Namespace = rule.Namespace;
            existing.MatchText = rule.MatchText;
            existing.Query = rule.Query;
            existing.Threshold = rule.Threshold;
            existing.WindowMinutes = rule.WindowMinutes;
            existing.Severity = rule.Severity;
            existing.RunbookUrl = rule.RunbookUrl;
            existing.IsEnabled = rule.IsEnabled;
            existing.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);

        // Now what the saved rule no longer watches. The evaluator only looks at an enabled rule,
        // and only on the clusters the rule covers, and an incident's fingerprint names the cluster
        // it was raised on. So an incident of a rule saved switched off, or on a cluster the rule no
        // longer covers, would never be looked at again: it would stay open, with no all-clear,
        // until somebody closed it by hand. It is closed here instead, as the rule's own switch
        // already did. No cluster means every one of the tenant's, so a rule watching them all
        // leaves everything to the evaluator.
        if (!rule.IsEnabled)
        {
            await ResolveOpenIncidentsAsync(db, rule.Id, ct);
        }
        else if (rule.ClusterId is Guid watched)
        {
            await ResolveOpenIncidentsAsync(db, rule.Id, ct, exceptOnCluster: watched);
        }

        return null;
    }

    private static string Cap(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];

    public async Task SetEnabledAsync(Guid tenantId, Guid id, bool enabled, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        TelemetryAlertRule? rule = await db.TelemetryAlertRules.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId, ct);
        if (rule is null) return;
        rule.IsEnabled = enabled;
        rule.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (!enabled) await ResolveOpenIncidentsAsync(db, id, ct);
    }

    public async Task DeleteAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        int deleted = await db.TelemetryAlertRules.Where(r => r.Id == id && r.TenantId == tenantId).ExecuteDeleteAsync(ct);
        if (deleted > 0) await ResolveOpenIncidentsAsync(db, id, ct);
    }

    /// <summary>
    /// Resolves any still-open incidents raised by a rule once it is disabled or deleted. The evaluator only
    /// touches incidents for currently-enabled rules, so without this an incident firing at the moment a rule
    /// is silenced would linger Active on the board forever with no all-clear.
    /// </summary>
    internal static async Task ResolveOpenIncidentsAsync(
        TelemetryDbContext db, Guid ruleId, CancellationToken ct, Guid? exceptOnCluster = null)
    {
        string prefix = $"telemetry:{ruleId:N}:";
        DateTime now = DateTime.UtcNow;
        await db.AlertIncidents
            .Where(i => i.Fingerprint.StartsWith(prefix) && i.Status != IncidentStatus.Resolved)
            .Where(i => exceptOnCluster == null || i.ClusterId != exceptOnCluster)
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.Status, IncidentStatus.Resolved)
                .SetProperty(i => i.ResolvedAt, now)
                .SetProperty(i => i.EndsAt, i => i.EndsAt ?? now)
                .SetProperty(i => i.UpdatedAt, now), ct);
    }
}
