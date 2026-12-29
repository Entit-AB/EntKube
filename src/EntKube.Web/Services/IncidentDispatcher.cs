using EntKube.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Tells people about the incidents EntKube raises itself — from a telemetry rule, a synthetic
/// check or an objective — the way <see cref="AlertSyncService"/> tells them about Alertmanager's:
/// through the tenant's routing rules (<see cref="NotificationService.RouteAsync"/>), and for a
/// critical one, the person on call as well. A maintenance window holds the noise back. Sends are
/// best-effort and logged, so one bad channel or mailbox cannot cost the rest of the batch theirs.
///
/// <para>⚠️ It used to send every incident to every enabled channel whatever the routing rules
/// said, and never paged anyone on call.</para>
/// </summary>
public class IncidentDispatcher(
    // Telemetry's own context: NotificationChannels is its table, and the maintenance window —
    // Fleet's — now comes from IFleetApi, which is what was keeping this service on the
    // all-seeing one.
    IDbContextFactory<EntKube.Web.Data.Modules.TelemetryDbContext> dbFactory,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    NotificationService notifications,
    StormSuppressionService stormSuppression,
    Tickets.AlertTicketBridge alertTickets,
    EntKube.Contracts.Support.ISupportApi support,
    ILogger<IncidentDispatcher> logger)
{
    public async Task DispatchAsync(
        Guid tenantId, Guid clusterId,
        IReadOnlyList<AlertIncident> firing, IReadOnlyList<AlertIncident> resolved, CancellationToken ct = default)
    {
        if (firing.Count == 0 && resolved.Count == 0) return;

        using EntKube.Web.Data.Modules.TelemetryDbContext db = dbFactory.CreateDbContext();
        DateTime now = DateTime.UtcNow;

        // §14.3: the ticket is opened whether or not anyone is notified. A maintenance
        // window suppresses the noise, not the record that the alert fired.
        await alertTickets.OpenForIncidentsAsync(tenantId, firing, ct);
        await alertTickets.NoteIncidentResolvedAsync(resolved, now, ct);

        bool inMaintenance = await fleet.IsInMaintenanceAsync(tenantId, clusterId, now, ct);
        if (inMaintenance)
        {
            logger.LogInformation(
                "Suppressing {Firing} firing / {Resolved} resolved telemetry notifications for cluster {Cluster} (maintenance window active).",
                firing.Count, resolved.Count, clusterId);
            return;
        }

        // No early return when there are no channels: a critical incident still goes to whoever
        // is on call, which is the path that does not depend on a channel having been set up.
        List<NotificationChannel> channels = await db.NotificationChannels
            .Where(c => c.TenantId == tenantId && c.CustomerId == null && c.IsEnabled)
            .ToListAsync(ct);

        List<AlertRoutingRule> routingRules = await db.AlertRoutingRules
            .Where(r => r.TenantId == tenantId && r.IsEnabled)
            .OrderBy(r => r.Priority)
            .ToListAsync(ct);

        // Collapse a storm to one notification per root cause (throttled across cycles).
        HashSet<Guid> notifiable = await stormSuppression.SelectNotifiableAsync(firing, ct);
        int suppressed = firing.Count - notifiable.Count;
        if (suppressed > 0)
            logger.LogInformation(
                "Storm suppression: notifying {Notify} of {Total} firing telemetry incidents on cluster {Cluster} ({Suppressed} correlated/throttled).",
                notifiable.Count, firing.Count, clusterId, suppressed);

        // Who is on call is asked once per cluster, and only when something critical is new.
        IReadOnlyList<EntKube.Contracts.Support.OnCallContact>? onCall = null;

        foreach (AlertIncident inc in firing)
        {
            if (!notifiable.Contains(inc.Id))
            {
                continue;
            }

            await SafeRouteAsync(inc, channels, routingRules, isFiring: true, ct);

            // A critical incident also goes to the person on call, whatever the channels and
            // routing rules did with it — as an Alertmanager alert does.
            if (OnCallPaging.Pages(inc))
            {
                onCall = await SafePageAsync(inc, tenantId, clusterId, onCall, channels.Count, now, ct);
            }
        }

        foreach (AlertIncident inc in resolved)
        {
            await SafeRouteAsync(inc, channels, routingRules, isFiring: false, ct);
        }
    }

    private async Task SafeRouteAsync(
        AlertIncident inc, List<NotificationChannel> channels, List<AlertRoutingRule> rules, bool isFiring, CancellationToken ct)
    {
        try
        {
            await notifications.RouteAsync(inc, channels, rules, isFiring, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Notification send failed (incident {Id})", inc.Id);
        }
    }

    /// <summary>Pages whoever is on call about one critical incident, and hands back who that is.</summary>
    private async Task<IReadOnlyList<EntKube.Contracts.Support.OnCallContact>?> SafePageAsync(
        AlertIncident inc, Guid tenantId, Guid clusterId,
        IReadOnlyList<EntKube.Contracts.Support.OnCallContact>? onCall, int channelCount, DateTime now, CancellationToken ct)
    {
        try
        {
            onCall ??= await support.GetOnCallNowAsync(tenantId, now, ct);
            IReadOnlyList<string> reached = await notifications.PageOnCallAsync(inc, tenantId, onCall, ct);

            if (reached.Count == 0)
            {
                // Said loudly, because this is the six-hour silence of 2026-11-30 in the making:
                // a critical incident, and no person it could be sent to.
                logger.LogError(
                    "Critical incident {Alert} on cluster {ClusterId} reached nobody on call for tenant {TenantId}: "
                    + "{OnCallCount} on the roster right now, {ChannelCount} notification channel(s) configured",
                    inc.AlertName, clusterId, tenantId, onCall.Count, channelCount);
            }
            else
            {
                logger.LogInformation(
                    "Paged {OnCall} about critical incident {Alert} on cluster {ClusterId}",
                    string.Join(", ", reached), inc.AlertName, clusterId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not page whoever is on call about critical incident {Id}", inc.Id);
        }

        return onCall;
    }
}
