using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// The tenant's on-call rota through the API, so an agent can do what an operator does on the
/// On-Call page: see who is on call and how to reach them, keep the schedules, put people on the
/// rota and take them off, and write a handover note.
///
/// <para>The story: the tenant has a schedule with Alice on call now, reachable by phone. A
/// second tenant has a rota of its own with somebody on it now; every route here must treat it as
/// though it did not exist.</para>
///
/// <para>The page's levels, on Incidents: reading is <c>incidents:read</c> (View), a handover note
/// is <c>incidents:write</c> (Edit), and everything that decides who is paged is
/// <c>incidents:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class OnCallApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid scheduleId = Guid.NewGuid();
    private readonly Guid alicesShift = Guid.NewGuid();
    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerScheduleId = Guid.NewGuid();
    private readonly Guid strangerShiftId = Guid.NewGuid();

    public OnCallApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private string ScheduleName => $"oc-primary-{suffix}";

    /// <summary>⚠️ Staged, principals first: foreign keys are enforced in this host.</summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"ocstranger-{suffix}", Slug = $"ocstranger-{suffix}" });
        db.SaveChanges();

        db.OnCallSchedules.AddRange(
            new OnCallSchedule { Id = scheduleId, TenantId = fixture.TokenTenantId, Name = ScheduleName },
            new OnCallSchedule { Id = strangerScheduleId, TenantId = strangerTenantId, Name = $"oc-theirs-{suffix}" });
        db.SaveChanges();

        DateTime now = DateTime.UtcNow;
        db.OnCallShifts.AddRange(
            new OnCallShift
            {
                Id = alicesShift, ScheduleId = scheduleId, AssigneeName = $"Alice {suffix}", AssigneePhone = "+46 70 123 45 67",
                StartsAt = now.AddHours(-1), EndsAt = now.AddHours(7),
            },
            new OnCallShift
            {
                Id = strangerShiftId, ScheduleId = strangerScheduleId, AssigneeName = $"Theirs {suffix}",
                StartsAt = now.AddHours(-1), EndsAt = now.AddHours(7),
            });
        db.SaveChanges();
    }

    public void Dispose()
    {
        using ApplicationDbContext db = Db();

        db.OnCallSchedules.RemoveRange(db.OnCallSchedules.Where(s => s.Name.EndsWith(suffix)));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 || body[0] is not ('{' or '[') ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    [Fact]
    public async Task ListGetAndNow_TheTenantsRota_WithHowToReachThem_NeverAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/on-call/schedules", ApiScopes.IncidentsRead);
        (HttpStatusCode one, JsonElement schedule, string oneRaw) =
            await CallAsync("GET", $"/api/v1/on-call/schedules/{scheduleId}", ApiScopes.IncidentsRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/on-call/schedules/{strangerScheduleId}", ApiScopes.IncidentsRead);
        (HttpStatusCode nowStatus, JsonElement now, string nowRaw) =
            await CallAsync("GET", "/api/v1/on-call/now", ApiScopes.IncidentsRead);
        (HttpStatusCode alertsOnly, _, _) =
            await CallAsync("GET", "/api/v1/on-call/schedules", ApiScopes.AlertsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("schedules").EnumerateArray().Select(s => s.GetProperty("name").GetString())
            .Where(n => n!.EndsWith(suffix)).Should().Equal(ScheduleName);

        one.Should().Be(HttpStatusCode.OK, oneRaw);
        JsonElement alice = schedule.GetProperty("shifts").EnumerateArray().Single();
        alice.GetProperty("assigneePhone").GetString().Should().Be("+46 70 123 45 67");
        alice.GetProperty("affiliation").GetString().Should().Be("Employee");

        theirs.Should().Be(HttpStatusCode.NotFound);

        nowStatus.Should().Be(HttpStatusCode.OK, nowRaw);
        string[] onCallNow = [.. now.GetProperty("shifts").EnumerateArray().Select(sh => sh.GetProperty("assigneeName").GetString()!)];
        onCallNow.Should().Contain($"Alice {suffix}").And.NotContain($"Theirs {suffix}");

        alertsOnly.Should().Be(HttpStatusCode.Forbidden, "the rota is the Incidents page's, not Alerting's");
    }

    [Fact]
    public async Task Schedules_AreKeptAtManage_TakenOutOfService_AndATakenNameIsAConflict()
    {
        (HttpStatusCode atWrite, _, _) = await CallAsync("POST", "/api/v1/on-call/schedules", ApiScopes.IncidentsWrite,
            JsonSerializer.Serialize(new { name = $"oc-nights-{suffix}" }));
        (HttpStatusCode made, JsonElement nights, string madeRaw) = await CallAsync("POST", "/api/v1/on-call/schedules", ApiScopes.IncidentsManage,
            JsonSerializer.Serialize(new { name = $"oc-nights-{suffix}", description = "Out of hours" }));
        (HttpStatusCode taken, _, _) = await CallAsync("POST", "/api/v1/on-call/schedules", ApiScopes.IncidentsManage,
            JsonSerializer.Serialize(new { name = ScheduleName.ToUpperInvariant() }));
        (HttpStatusCode nameless, _, _) = await CallAsync("POST", "/api/v1/on-call/schedules", ApiScopes.IncidentsManage,
            JsonSerializer.Serialize(new { name = "  " }));

        atWrite.Should().Be(HttpStatusCode.Forbidden);
        made.Should().Be(HttpStatusCode.OK, madeRaw);
        nights.GetProperty("isEnabled").GetBoolean().Should().BeTrue();
        taken.Should().Be(HttpStatusCode.Conflict);
        nameless.Should().Be(HttpStatusCode.BadRequest);

        (HttpStatusCode off, JsonElement offBody, string offRaw) = await CallAsync("PUT", $"/api/v1/on-call/schedules/{scheduleId}",
            ApiScopes.IncidentsManage, JsonSerializer.Serialize(new { isEnabled = false }));
        (_, JsonElement now, _) = await CallAsync("GET", "/api/v1/on-call/now", ApiScopes.IncidentsRead);
        (HttpStatusCode theirs, _, _) = await CallAsync("PUT", $"/api/v1/on-call/schedules/{strangerScheduleId}",
            ApiScopes.IncidentsManage, JsonSerializer.Serialize(new { isEnabled = false }));

        off.Should().Be(HttpStatusCode.OK, offRaw);
        offBody.GetProperty("name").GetString().Should().Be(ScheduleName);
        now.GetProperty("shifts").EnumerateArray().Select(sh => sh.GetProperty("assigneeName").GetString())
            .Should().NotContain($"Alice {suffix}", "her schedule is out of service");
        theirs.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.OnCallSchedules.AsNoTracking().Single(s => s.Id == strangerScheduleId).IsEnabled.Should().BeTrue();

        Guid nightsId = nights.GetProperty("id").GetGuid();
        (HttpStatusCode deleted, _, _) = await CallAsync("DELETE", $"/api/v1/on-call/schedules/{nightsId}", ApiScopes.IncidentsManage);
        deleted.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Shifts_GoOnAndOffTheRotaAtManage_AndAHandoverIsWrittenAtWrite()
    {
        DateTime starts = DateTime.UtcNow.AddDays(3);
        string bo = JsonSerializer.Serialize(new
        {
            assigneeName = $"Bo {suffix}", assigneePhone = "+46 70 000 00 00", assigneeTeamsHandle = "bo@entit.se",
            startsAt = starts, endsAt = starts.AddHours(8),
        });

        (HttpStatusCode atWrite, _, _) = await CallAsync("POST", $"/api/v1/on-call/schedules/{scheduleId}/shifts", ApiScopes.IncidentsWrite, bo);
        (HttpStatusCode added, JsonElement shift, string addedRaw) =
            await CallAsync("POST", $"/api/v1/on-call/schedules/{scheduleId}/shifts", ApiScopes.IncidentsManage, bo);
        (HttpStatusCode namingNobody, _, string nobodyRaw) = await CallAsync("POST", $"/api/v1/on-call/schedules/{scheduleId}/shifts",
            ApiScopes.IncidentsManage, JsonSerializer.Serialize(new
            {
                assigneeName = $"Partner {suffix}", affiliation = "Partner", startsAt = starts, endsAt = starts.AddHours(8),
            }));
        (HttpStatusCode onTheirs, _, _) =
            await CallAsync("POST", $"/api/v1/on-call/schedules/{strangerScheduleId}/shifts", ApiScopes.IncidentsManage, bo);

        atWrite.Should().Be(HttpStatusCode.Forbidden);
        added.Should().Be(HttpStatusCode.OK, addedRaw);
        shift.GetProperty("assigneeTeamsHandle").GetString().Should().Be("bo@entit.se");
        namingNobody.Should().Be(HttpStatusCode.BadRequest, nobodyRaw);
        onTheirs.Should().Be(HttpStatusCode.NotFound);

        (HttpStatusCode handedOver, JsonElement alice, string handoverRaw) = await CallAsync("PUT", $"/api/v1/on-call/shifts/{alicesShift}/handover",
            ApiScopes.IncidentsWrite, JsonSerializer.Serialize(new { notes = "INC-42 still open." }));
        (HttpStatusCode plantedOnTheirs, _, _) = await CallAsync("PUT", $"/api/v1/on-call/shifts/{strangerShiftId}/handover",
            ApiScopes.IncidentsWrite, JsonSerializer.Serialize(new { notes = "planted" }));

        handedOver.Should().Be(HttpStatusCode.OK, handoverRaw);
        alice.GetProperty("handoverNotes").GetString().Should().Be("INC-42 still open.");
        plantedOnTheirs.Should().Be(HttpStatusCode.NotFound);

        Guid boId = shift.GetProperty("id").GetGuid();
        (HttpStatusCode offAtWrite, _, _) = await CallAsync("DELETE", $"/api/v1/on-call/shifts/{boId}", ApiScopes.IncidentsWrite);
        (HttpStatusCode off, _, _) = await CallAsync("DELETE", $"/api/v1/on-call/shifts/{boId}", ApiScopes.IncidentsManage);
        (HttpStatusCode theirsOff, _, _) = await CallAsync("DELETE", $"/api/v1/on-call/shifts/{strangerShiftId}", ApiScopes.IncidentsManage);

        offAtWrite.Should().Be(HttpStatusCode.Forbidden);
        off.Should().Be(HttpStatusCode.NoContent);
        theirsOff.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.OnCallShifts.AsNoTracking().Should().Contain(sh => sh.Id == strangerShiftId && sh.HandoverNotes == null);
    }
}
