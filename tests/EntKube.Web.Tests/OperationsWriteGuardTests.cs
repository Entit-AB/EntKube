using EntKube.Web.Data;

namespace EntKube.Web.Tests;

/// <summary>
/// The tenant page's operations sections — monitoring, alerting, cost, disaster recovery, API
/// tokens and groups — each ask the person's role before they change anything.
///
/// <para>A section is already refused as a whole to someone without View on its permission. What
/// this holds is the next step: that being able to look at a section is not the same as being able
/// to change it. Every handler that writes asks for its permission and level first, in the handler,
/// because a Blazor event reaches the server whatever the page showed.</para>
/// </summary>
public class OperationsWriteGuardTests
{
    private static readonly string[] Components =
    [
        "Tenants/TenantMonitoringOverview.razor",
        "Tenants/TenantLogsTab.razor",
        "Tenants/LogAnalytics.razor",
        "Tenants/ErrorTracking.razor",
        "Tenants/TenantTracesTab.razor",
        "Tenants/SyntheticChecks.razor",
        "Tenants/ServiceLevelObjectives.razor",
        "Tenants/TenantMetricsTab.razor",
        "Tenants/TenantInfraMetricsTab.razor",
        "Tenants/InfrastructureMetrics.razor",
        "Tenants/TenantDashboardsTab.razor",
        "Tenants/DashboardView.razor",
        "Tenants/DashboardPanelCard.razor",
        "Tenants/TenantRumTab.razor",
        "Tenants/RumSitesAdmin.razor",
        "Tenants/TenantOpsAnalyticsTab.razor",
        "Tenants/TenantTelemetrySettings.razor",
        "Tenants/IngressDashboardTab.razor",
        "Tenants/OperationsAdvisorTab.razor",
        "Tenants/TenantAlertsTab.razor",
        "Tenants/TenantAlertRulesTab.razor",
        "Tenants/TelemetryAlertRulesTab.razor",
        "Tenants/AlertRoutingTab.razor",
        "Tenants/NotificationChannels.razor",
        "Tenants/NotificationProviders.razor",
        "Tenants/MaintenanceWindows.razor",
        "Tenants/CostTab.razor",
        "Tenants/DisasterRecoveryTab.razor",
        "Tenants/ApiTokensTab.razor",
        "Tenants/GroupTab.razor",
    ];

    private static readonly GuardedWrite[] Writes =
    [
        // ── Monitoring: what the tenant has chosen to watch ──

        // A saved log query, a dashboard and an error issue's status are ways of looking at
        // telemetry the tenant already collects. Saving, removing or triaging them loses no
        // telemetry, so they are the day-to-day level.
        new("Tenants/LogAnalytics.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/LogAnalytics.razor", "DeleteAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/ErrorTracking.razor", "SetStatusAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/TenantDashboardsTab.razor", "CreateAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/TenantDashboardsTab.razor", "DeleteAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/DashboardView.razor", "DoneEditingAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/DashboardView.razor", "RemovePanelAsync", TenantFeature.Monitoring, AccessLevel.Edit),

        // A synthetic check makes EntKube request a URL on a schedule and raise incidents; an
        // objective measures a service against a promise. Each also keeps an alert rule of its
        // own, and removing one resolves that rule's open incidents — but the rule is the check's
        // or the objective's, so their own Monitoring level decides. Bringing one into being or
        // taking it away is the top level; changing or pausing an existing one is day-to-day.
        // Except that pointing an existing objective at something else to measure — another kind,
        // check, service, cluster or latency threshold — forgets every day it has measured, and
        // the raw data those days came from is gone: that save is the top level too
        // (OperationsSectionGuardTests holds it, since the table cannot tell the two saves apart).
        new("Tenants/SyntheticChecks.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Manage),
        new("Tenants/SyntheticChecks.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/SyntheticChecks.razor", "ToggleAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/SyntheticChecks.razor", "DeleteAsync", TenantFeature.Monitoring, AccessLevel.Manage),
        new("Tenants/ServiceLevelObjectives.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Manage),
        new("Tenants/ServiceLevelObjectives.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/ServiceLevelObjectives.razor", "DeleteAsync", TenantFeature.Monitoring, AccessLevel.Manage),

        // A RUM site is a public collection endpoint that browsers anywhere post to. Creating
        // one, deleting one (with its alert rules), or changing which customer's portal sees its
        // data is the top level. Pausing it, rotating its key or editing its origins and sample
        // rate is day-to-day.
        new("Tenants/RumSitesAdmin.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Manage),
        new("Tenants/RumSitesAdmin.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/RumSitesAdmin.razor", "ToggleAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/RumSitesAdmin.razor", "RotateAsync", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/RumSitesAdmin.razor", "DeleteAsync", TenantFeature.Monitoring, AccessLevel.Manage),

        // Where the tenant's telemetry is stored decides where its data lives from now on, and
        // what was written before stays behind in the old store: the top level.
        new("Tenants/TenantTelemetrySettings.razor", "SaveAsync", TenantFeature.Monitoring, AccessLevel.Manage),

        // Triage of the advisor's findings and the digest's timing, the same level FleetAdvisor
        // already asks for the same actions.
        new("Tenants/OperationsAdvisorTab.razor", "SaveDigest", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/OperationsAdvisorTab.razor", "Acknowledge", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/OperationsAdvisorTab.razor", "Snooze", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/OperationsAdvisorTab.razor", "Dismiss", TenantFeature.Monitoring, AccessLevel.Edit),
        new("Tenants/OperationsAdvisorTab.razor", "Reactivate", TenantFeature.Monitoring, AccessLevel.Edit),

        // ── Alerting: who is told, and about what ──

        // The alerts tab was guarded before this work (PR #500), asking at the moment of writing
        // rather than reading the page's permissions: working an incident is the incidents
        // permission's, a remediation changes a cluster, and a silence decides what nobody hears.
        new("Tenants/TenantAlertsTab.razor", "AcknowledgeIncident", TenantFeature.Incidents, AccessLevel.Edit),
        new("Tenants/TenantAlertsTab.razor", "ResolveIncident", TenantFeature.Incidents, AccessLevel.Edit),
        new("Tenants/TenantAlertsTab.razor", "BulkAcknowledge", TenantFeature.Incidents, AccessLevel.Edit),
        new("Tenants/TenantAlertsTab.razor", "ExecuteRemediation", TenantFeature.Clusters, AccessLevel.Edit),
        new("Tenants/TenantAlertsTab.razor", "SubmitSilence", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/TenantAlertsTab.razor", "SubmitBulkSilence", TenantFeature.Alerting, AccessLevel.Edit),

        // Alert rules, routing rules and maintenance windows tune what reaches people. They carry
        // the same weight as a silence: day-to-day, and nothing is lost when one goes.
        new("Tenants/TelemetryAlertRulesTab.razor", "SaveAsync", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/TelemetryAlertRulesTab.razor", "ToggleAsync", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/TelemetryAlertRulesTab.razor", "DeleteAsync", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/AlertRoutingTab.razor", "SaveRule", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/AlertRoutingTab.razor", "DeleteRule", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/MaintenanceWindows.razor", "Save", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/MaintenanceWindows.razor", "Delete", TenantFeature.Alerting, AccessLevel.Edit),

        // A notification channel is a destination alerts leave the platform for, holding its own
        // webhook URL or token: adding or removing one is the top level. Pausing it or sending it
        // a test message is day-to-day.
        new("Tenants/NotificationChannels.razor", "SaveChannel", TenantFeature.Alerting, AccessLevel.Manage),
        new("Tenants/NotificationChannels.razor", "DeleteChannel", TenantFeature.Alerting, AccessLevel.Manage),
        new("Tenants/NotificationChannels.razor", "AskToDeleteAsync", TenantFeature.Alerting, AccessLevel.Manage),
        new("Tenants/NotificationChannels.razor", "ToggleEnabled", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/NotificationChannels.razor", "TestChannel", TenantFeature.Alerting, AccessLevel.Edit),

        // The SMTP server and Graph registration every channel sends through. Changing or testing
        // them is day-to-day — the stored secret is only ever sent back where it came from —
        // and removing one silences every channel of its kind, which is the top level.
        new("Tenants/NotificationProviders.razor", "SaveSmtp", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/NotificationProviders.razor", "TestSmtp", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/NotificationProviders.razor", "DeleteSmtp", TenantFeature.Alerting, AccessLevel.Manage),
        new("Tenants/NotificationProviders.razor", "SaveTeams", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/NotificationProviders.razor", "TestTeams", TenantFeature.Alerting, AccessLevel.Edit),
        new("Tenants/NotificationProviders.razor", "DeleteTeams", TenantFeature.Alerting, AccessLevel.Manage),

        // ── Cost ──

        // A cluster's price sheet drives chargeback and the hourly ledger: changing how an
        // existing cluster is priced.
        new("Tenants/CostTab.razor", "SaveRateAsync", TenantFeature.Cost, AccessLevel.Edit),

        // ── Disaster recovery ──

        // Taking a backup now, or adding a schedule, protects more. Replacing a schedule that
        // already exists can shorten its retention so existing backups age out, and deleting one
        // stops protection: both are the top level. A schedule name must be a plain Kubernetes
        // name before it is checked, so YAML cannot read it as an existing schedule's name
        // (DisasterRecoveryTests holds that).
        new("Tenants/DisasterRecoveryTab.razor", "BackupNowAsync", TenantFeature.Backups, AccessLevel.Edit),
        new("Tenants/DisasterRecoveryTab.razor", "SaveScheduleAsync", TenantFeature.Backups, AccessLevel.Edit),
        new("Tenants/DisasterRecoveryTab.razor", "SaveScheduleAsync", TenantFeature.Backups, AccessLevel.Manage),
        new("Tenants/DisasterRecoveryTab.razor", "DeleteScheduleAsync", TenantFeature.Backups, AccessLevel.Manage),

        // ── API tokens ──

        // A token is a credential that acts on the tenant without anyone signed in. Minting one
        // brings a credential into being and revoking one cannot be undone: both the top level.
        new("Tenants/ApiTokensTab.razor", "CreateAsync", TenantFeature.ApiTokens, AccessLevel.Manage),
        new("Tenants/ApiTokensTab.razor", "RevokeAsync", TenantFeature.ApiTokens, AccessLevel.Manage),

        // ── Groups ──

        // A group is the top-level thing of its permission: creating or deleting one.
        new("Tenants/GroupTab.razor", "Create", TenantFeature.Groups, AccessLevel.Manage),
        new("Tenants/GroupTab.razor", "Delete", TenantFeature.Groups, AccessLevel.Manage),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        new("Tenants/LogAnalytics.razor", "RunAsync",
            "LogPipelineService.RunAsync parses the query, checks the cluster is the tenant's and reads logs; it writes nothing"),
        new("Tenants/DashboardPanelCard.razor", "RefreshAsync",
            "draws a panel: LogPipelineService.RunAsync only reads logs, the other branches query metrics and traces"),
        new("Tenants/CostTab.razor", "RecalculateAsync",
            "recomputes the cost report and hands it to CostScanCache, an in-memory dictionary the hourly scan also fills; nothing is persisted"),
        new("Tenants/DisasterRecoveryTab.razor", "RefreshAsync",
            "reads Velero's status from each cluster and hands it to DrScanCache, an in-memory dictionary the hourly scan also fills; nothing is persisted"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);
}
