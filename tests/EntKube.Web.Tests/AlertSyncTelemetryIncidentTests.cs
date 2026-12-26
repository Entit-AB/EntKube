using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The Alertmanager sync closes only the incidents that Alertmanager raised.
///
/// <para>Every two minutes <see cref="AlertSyncService"/> asks a cluster's Alertmanager what is
/// firing and closes each open incident that is no longer on that list. But not every incident on
/// a cluster comes from Alertmanager: EntKube raises its own for synthetic checks, SLO budgets and
/// log, trace and RUM alert rules, with fingerprints that start <c>telemetry:</c>. Alertmanager
/// has never heard of those, so the sync closed every one of them on every pass. The telemetry
/// evaluator then found its rule still breached and opened the incident again — wiping whoever had
/// acknowledged it and restarting its clock. On any cluster with Prometheus, a telemetry incident
/// flapped every couple of minutes: an all-clear went out, the acknowledgement was lost, and the
/// time-to-resolve was wrong.</para>
///
/// <para>What is covered here: the decision of which open incidents the sync closes. What is NOT
/// covered: loading the incidents, saving them and sending the all-clear — one line each in
/// <c>SyncClusterAsync</c>, deliberately free of decisions, and unreachable in a test because the
/// Alertmanager call goes through a concrete <see cref="PrometheusService"/>.</para>
/// </summary>
public class AlertSyncTelemetryIncidentTests
{
    private static readonly DateTime Noon = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TenPast = Noon.AddMinutes(10);

    private static readonly Guid ClusterId = Guid.NewGuid();

    private static AlertIncident Open(string fingerprint, string alertName) => new AlertIncident
    {
        Id = Guid.NewGuid(),
        ClusterId = ClusterId,
        Fingerprint = fingerprint,
        AlertName = alertName,
        Severity = "critical",
        StartsAt = Noon,
        Status = IncidentStatus.Active,
        CreatedAt = Noon,
        UpdatedAt = Noon,
    };

    [Fact]
    public void ResolveVanishedIncidents_AcknowledgedTelemetryIncident_StaysOpenAndAcknowledged()
    {
        // Arrange — a synthetic check that EntKube raised itself is failing, and the on-call
        // engineer has said "I've got this". Alertmanager is quiet: it never knew about it.
        AlertIncident syntheticCheck = Open($"telemetry:{Guid.NewGuid():N}:{ClusterId:N}", "Checkout synthetic check");
        syntheticCheck.Status = IncidentStatus.Acknowledged;
        syntheticCheck.AcknowledgedBy = "oncall@example.com";
        syntheticCheck.AcknowledgedAt = Noon.AddMinutes(1);

        HashSet<string> liveInAlertmanager = [];

        // Act — the sync runs ten minutes later.
        List<AlertIncident> resolved = AlertSyncService.ResolveVanishedIncidents(
            [syntheticCheck], liveInAlertmanager, TenPast);

        // Assert — the incident is the evaluator's to close, not the sync's. It stays open, the
        // acknowledgement stands, its clock is untouched, and nobody is told it cleared.
        resolved.Should().BeEmpty();
        syntheticCheck.Status.Should().Be(IncidentStatus.Acknowledged);
        syntheticCheck.AcknowledgedBy.Should().Be("oncall@example.com");
        syntheticCheck.ResolvedAt.Should().BeNull();
        syntheticCheck.EndsAt.Should().BeNull();
        syntheticCheck.StartsAt.Should().Be(Noon);
    }

    /// <summary>
    /// Pairs with the test above: the sync still closes what Alertmanager owns. A sync that
    /// closed nothing would pass that test and leave every cleared Prometheus alert open forever.
    /// </summary>
    [Fact]
    public void ResolveVanishedIncidents_AlertmanagerIncidentNoLongerFiring_IsResolved()
    {
        // Arrange — an ordinary Prometheus alert, fingerprinted by Alertmanager, has stopped
        // firing; a second one is still firing.
        AlertIncident cleared = Open("a1b2c3d4e5f60718", "KubePodCrashLooping");
        AlertIncident stillFiring = Open("0f1e2d3c4b5a6978", "KubeNodeNotReady");

        HashSet<string> liveInAlertmanager = ["0f1e2d3c4b5a6978"];

        // Act
        List<AlertIncident> resolved = AlertSyncService.ResolveVanishedIncidents(
            [cleared, stillFiring], liveInAlertmanager, TenPast);

        // Assert — the cleared one is closed and handed back for its all-clear; the one still
        // firing stays open.
        resolved.Should().ContainSingle().Which.Should().BeSameAs(cleared);
        cleared.Status.Should().Be(IncidentStatus.Resolved);
        cleared.ResolvedAt.Should().Be(TenPast);
        cleared.EndsAt.Should().Be(TenPast);
        stillFiring.Status.Should().Be(IncidentStatus.Active);
        stillFiring.UpdatedAt.Should().Be(TenPast);
    }
}
