using EntKube.Contracts.Support;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// A critical alert reaches whoever is on call.
///
/// <para>On 2026-11-30 two workloads were down for six hours and nothing reached anyone.
/// Alerts went to a tenant's notification channels and nowhere else — a tenant with no
/// channel, or with a routing rule pointing at a disabled one, heard nothing — and the
/// on-call roster, which knew exactly who should have been told, was never asked.</para>
///
/// <para>What is covered here: who the roster says is on call (for the asking tenant and no
/// other), and which alerts are worth waking them for. What is NOT covered: the SMTP send
/// itself, and the place in AlertSyncService that calls these.</para>
/// </summary>
public class OnCallPagingTests : IDisposable
{
    private static readonly DateTime Now = new DateTime(2026, 11, 30, 7, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly ApplicationDbContext db;

    private readonly Guid ourTenant = Guid.NewGuid();
    private readonly Guid theirTenant = Guid.NewGuid();

    public OnCallPagingTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        factory = new TestDbContextFactory(connection);
        db = factory.CreateDbContext();
        db.Database.EnsureCreated();

        db.Tenants.Add(new Tenant { Id = ourTenant, Name = "Ours", Slug = $"ours-{ourTenant:N}" });
        db.Tenants.Add(new Tenant { Id = theirTenant, Name = "Theirs", Slug = $"theirs-{theirTenant:N}" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private void Shift(
        Guid tenantId, string name, string? email, DateTime from, DateTime to, bool scheduleEnabled = true)
    {
        OnCallSchedule schedule = new OnCallSchedule
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = $"Jour {name} {Guid.NewGuid():N}"[..24], IsEnabled = scheduleEnabled,
        };
        schedule.Shifts.Add(new OnCallShift
        {
            Id = Guid.NewGuid(), AssigneeName = name, AssigneeEmail = email, StartsAt = from, EndsAt = to,
        });
        db.OnCallSchedules.Add(schedule);
        db.SaveChanges();
    }

    private static AlertIncident Incident(string severity) => new AlertIncident
    {
        Id = Guid.NewGuid(), ClusterId = Guid.NewGuid(), Fingerprint = "f", AlertName = "DeploymentReplicasUnavailable",
        Severity = severity,
    };

    // ── Who is on call ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task OnCallNow_IsWhoeverTheRosterHasAtThatMoment()
    {
        Shift(ourTenant, "Anna", "anna@example.com", Now.AddHours(-2), Now.AddHours(6));
        Shift(ourTenant, "Yesterday", "yesterday@example.com", Now.AddDays(-1), Now.AddHours(-8));
        Shift(ourTenant, "Tomorrow", "tomorrow@example.com", Now.AddHours(8), Now.AddDays(1));

        IReadOnlyList<OnCallContact> onCall = await new SupportApi(factory).GetOnCallNowAsync(ourTenant, Now);

        onCall.Should().Equal(new OnCallContact("Anna", "anna@example.com"));
    }

    [Fact]
    public async Task OnCallNow_NeverAnswersWithAnotherTenantsRoster()
    {
        Shift(theirTenant, "Theirs", "theirs@example.com", Now.AddHours(-2), Now.AddHours(6));

        (await new SupportApi(factory).GetOnCallNowAsync(ourTenant, Now)).Should().BeEmpty();
    }

    [Fact]
    public async Task OnCallNow_LeavesOutADisabledSchedule_AndAnyoneWithNoAddress()
    {
        Shift(ourTenant, "Paused", "paused@example.com", Now.AddHours(-2), Now.AddHours(6), scheduleEnabled: false);
        Shift(ourTenant, "NoMail", null, Now.AddHours(-2), Now.AddHours(6));

        (await new SupportApi(factory).GetOnCallNowAsync(ourTenant, Now)).Should().BeEmpty();
    }

    [Fact]
    public async Task OnCallNow_NamesAPersonOnTwoRostersOnce()
    {
        // A handover overlap, or one person on two schedules: one page, not two.
        Shift(ourTenant, "Anna", "anna@example.com", Now.AddHours(-2), Now.AddHours(6));
        Shift(ourTenant, "Anna", "ANNA@example.com", Now.AddHours(-1), Now.AddHours(1));

        (await new SupportApi(factory).GetOnCallNowAsync(ourTenant, Now)).Should().ContainSingle();
    }

    // ── Which alerts are worth a page ───────────────────────────────────────────────

    [Theory]
    [InlineData("critical", true)]
    [InlineData("Critical", true)]
    [InlineData("warning", false)]
    [InlineData("info", false)]
    [InlineData("", false)]
    public void OnlyACriticalAlert_PagesOnCall(string severity, bool pages)
    {
        OnCallPaging.Pages(Incident(severity)).Should().Be(pages);
    }
}
