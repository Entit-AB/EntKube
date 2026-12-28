using EntKube.Contracts.Support;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// The On-Call page through the API, below the HTTP layer: what a rota is answered as, what is
/// taken and refused when one is changed, and what a stranger's rota is answered as.
///
/// <para>The story: a tenant has two schedules. "Primary" is in service, with Alice on call now
/// (she has a phone and a Teams handle) and Bo on call tomorrow. "Weekend" is switched off, with
/// Carl on a shift now, which is why nobody pages Carl. The §18 register has Anna, cleared for
/// the customer's environments, and Dan, who is not. A second tenant has a rota, a shift and a
/// subconsultant of its own; every operation here treats them as though they did not exist.</para>
/// </summary>
public sealed class OnCallOperationsTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly OnCallOperationsApi sut;

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid primary = Guid.NewGuid();
    private readonly Guid weekend = Guid.NewGuid();
    private readonly Guid alicesShift = Guid.NewGuid();
    private readonly Guid bosShift = Guid.NewGuid();
    private readonly Guid carlsShift = Guid.NewGuid();
    private readonly Guid anna = Guid.NewGuid();
    private readonly Guid dan = Guid.NewGuid();

    private readonly Guid stranger = Guid.NewGuid();
    private readonly Guid theirSchedule = Guid.NewGuid();
    private readonly Guid theirShift = Guid.NewGuid();
    private readonly Guid theirSubconsultant = Guid.NewGuid();

    private readonly DateTime now = DateTime.UtcNow;

    public OnCallOperationsTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        TestDbContextFactory factory = new TestDbContextFactory(connection);
        sut = new OnCallOperationsApi(factory, new OnCallService(factory));

        Seed();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Reading ──

    [Fact]
    public async Task ListAsync_TheTenantsSchedules_ByName_WithTheirShiftsEarliestFirst()
    {
        IReadOnlyList<OnCallScheduleView> schedules = await sut.ListAsync(tenant);

        schedules.Select(s => s.Name).Should().Equal("Primary", "Weekend");
        schedules[0].Shifts.Select(sh => sh.AssigneeName).Should().Equal("Alice", "Bo");
        schedules[1].IsEnabled.Should().BeFalse();
        schedules.Should().NotContain(s => s.Id == theirSchedule);
    }

    [Fact]
    public async Task GetAsync_AShift_SaysHowToReachThem()
    {
        OnCallScheduleView? schedule = await sut.GetAsync(tenant, primary);

        OnCallShiftView alice = schedule!.Shifts.Single(sh => sh.Id == alicesShift);
        alice.AssigneePhone.Should().Be("+46 70 123 45 67");
        alice.AssigneeTeamsHandle.Should().Be("alice@entit.se");
        alice.Affiliation.Should().Be("Employee");
        alice.HandoverNotes.Should().Be("Disk alarm on prod-1 is known.");
    }

    [Fact]
    public async Task GetAsync_AStrangersSchedule_IsNotFound()
    {
        (await sut.GetAsync(tenant, theirSchedule)).Should().BeNull();
    }

    [Fact]
    public async Task NowAsync_WhoeverIsOnCall_OnSchedulesInService()
    {
        IReadOnlyList<OnCallShiftView> onCall = await sut.NowAsync(tenant);

        onCall.Select(sh => sh.AssigneeName).Should().Equal(["Alice"], "Carl's schedule is switched off and Bo's shift is tomorrow");
    }

    // ── Schedules ──

    [Fact]
    public async Task CreateScheduleAsync_IsInService_AndAnswered()
    {
        IncidentChange<OnCallScheduleView> made = await sut.CreateScheduleAsync(tenant, new NewOnCallSchedule("  Nights  ", "Out of hours"));

        made.Outcome.Should().Be(IncidentOutcome.Done);
        made.Value!.Name.Should().Be("Nights");
        made.Value.IsEnabled.Should().BeTrue();
        db.OnCallSchedules.AsNoTracking().Should().Contain(s => s.Id == made.Value.Id && s.TenantId == tenant);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task CreateScheduleAsync_WithoutAName_IsInvalid(string? name)
    {
        IncidentChange<OnCallScheduleView> made = await sut.CreateScheduleAsync(tenant, new NewOnCallSchedule(name, null));

        made.Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    [Fact]
    public async Task CreateScheduleAsync_TooLong_IsInvalid()
    {
        (await sut.CreateScheduleAsync(tenant, new NewOnCallSchedule(new string('n', 101), null)))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.CreateScheduleAsync(tenant, new NewOnCallSchedule("Nights", new string('d', 501))))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    [Fact]
    public async Task CreateScheduleAsync_ANameTheTenantUses_IsRefused_ButAStrangersIsFree()
    {
        IncidentChange<OnCallScheduleView> taken = await sut.CreateScheduleAsync(tenant, new NewOnCallSchedule("primary", null));
        IncidentChange<OnCallScheduleView> theirs = await sut.CreateScheduleAsync(tenant, new NewOnCallSchedule("Their rota", null));

        taken.Outcome.Should().Be(IncidentOutcome.Refused);
        taken.Refusal.Should().Contain("already has an on-call schedule called \"primary\"");
        theirs.Outcome.Should().Be(IncidentOutcome.Done);
    }

    [Fact]
    public async Task UpdateScheduleAsync_SwitchedOff_NobodyOnItIsOnCall()
    {
        IncidentChange<OnCallScheduleView> changed = await sut.UpdateScheduleAsync(
            tenant, primary, new OnCallScheduleChange(null, null, IsEnabled: false));

        changed.Outcome.Should().Be(IncidentOutcome.Done);
        changed.Value!.IsEnabled.Should().BeFalse();
        changed.Value.Name.Should().Be("Primary", "a field not given is left as it is");
        changed.Value.Description.Should().Be("Business hours");
        (await sut.NowAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateScheduleAsync_Renamed_AndAnEmptyDescriptionClearsIt()
    {
        IncidentChange<OnCallScheduleView> changed = await sut.UpdateScheduleAsync(
            tenant, primary, new OnCallScheduleChange("Daytime", "", null));

        changed.Value!.Name.Should().Be("Daytime");
        changed.Value.Description.Should().BeNull();
        changed.Value.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task UpdateScheduleAsync_OntoAnotherSchedulesName_IsRefused()
    {
        IncidentChange<OnCallScheduleView> changed = await sut.UpdateScheduleAsync(
            tenant, weekend, new OnCallScheduleChange("PRIMARY", null, null));

        changed.Outcome.Should().Be(IncidentOutcome.Refused);
    }

    [Fact]
    public async Task UpdateScheduleAsync_AStrangersSchedule_IsNotFound_AndStaysInService()
    {
        IncidentChange<OnCallScheduleView> changed = await sut.UpdateScheduleAsync(
            tenant, theirSchedule, new OnCallScheduleChange("hijacked", null, false));

        changed.Outcome.Should().Be(IncidentOutcome.NotFound);
        OnCallSchedule theirs = db.OnCallSchedules.AsNoTracking().Single(s => s.Id == theirSchedule);
        theirs.IsEnabled.Should().BeTrue();
        theirs.Name.Should().Be("Their rota");
    }

    [Fact]
    public async Task DeleteScheduleAsync_TakesItsShifts()
    {
        IncidentChange deleted = await sut.DeleteScheduleAsync(tenant, weekend);

        deleted.Outcome.Should().Be(IncidentOutcome.Done);
        db.OnCallSchedules.AsNoTracking().Should().NotContain(s => s.Id == weekend);
        db.OnCallShifts.AsNoTracking().Should().NotContain(sh => sh.Id == carlsShift);
    }

    [Fact]
    public async Task DeleteScheduleAsync_AStrangersSchedule_IsNotFound_AndStays()
    {
        (await sut.DeleteScheduleAsync(tenant, theirSchedule)).Outcome.Should().Be(IncidentOutcome.NotFound);
        db.OnCallSchedules.AsNoTracking().Should().Contain(s => s.Id == theirSchedule);
    }

    // ── Shifts ──

    [Fact]
    public async Task AddShiftAsync_WithEveryWayToReachThem()
    {
        IncidentChange<OnCallShiftView> added = await sut.AddShiftAsync(tenant, primary, Shift("Eve") with
        {
            AssigneeEmail = "eve@entit.se",
            AssigneePhone = "+46 70 000 00 00",
            AssigneeTeamsHandle = "eve@entit.se",
            Notes = "Covering for Bo",
        });

        added.Outcome.Should().Be(IncidentOutcome.Done);
        added.Value!.AssigneePhone.Should().Be("+46 70 000 00 00");
        added.Value.AssigneeTeamsHandle.Should().Be("eve@entit.se");
        added.Value.Affiliation.Should().Be("Employee");
        added.Value.ScheduleId.Should().Be(primary);
        db.OnCallShifts.AsNoTracking().Should().Contain(sh => sh.Id == added.Value.Id && sh.Notes == "Covering for Bo");
    }

    [Fact]
    public async Task AddShiftAsync_CoveredByASubconsultantTheAgreementAllows()
    {
        IncidentChange<OnCallShiftView> added = await sut.AddShiftAsync(tenant, primary, Shift("Anna") with
        {
            Affiliation = "Subconsultant",
            SubconsultantId = anna,
        });

        added.Outcome.Should().Be(IncidentOutcome.Done);
        added.Value!.SubconsultantId.Should().Be(anna);
        added.Value.Affiliation.Should().Be("Subconsultant");
    }

    [Fact]
    public async Task AddShiftAsync_SomebodyTheAgreementDoesNotYetAllow_IsRefused()
    {
        IncidentChange<OnCallShiftView> added = await sut.AddShiftAsync(tenant, primary, Shift("Dan") with
        {
            Affiliation = "Subconsultant",
            SubconsultantId = dan,
        });

        added.Outcome.Should().Be(IncidentOutcome.Refused);
        added.Refusal.Should().Contain("§18");
        db.OnCallShifts.AsNoTracking().Should().NotContain(sh => sh.AssigneeName == "Dan");
    }

    [Fact]
    public async Task AddShiftAsync_CoverFromOutsideNamingNobody_IsInvalid()
    {
        IncidentChange<OnCallShiftView> added = await sut.AddShiftAsync(tenant, primary, Shift("Somebody") with
        {
            Affiliation = "Partner",
        });

        added.Outcome.Should().Be(IncidentOutcome.Invalid);
        added.Refusal.Should().Contain("subconsultantId");
    }

    [Fact]
    public async Task AddShiftAsync_AStrangersSubconsultant_IsInvalid_AndNotNamed()
    {
        IncidentChange<OnCallShiftView> added = await sut.AddShiftAsync(tenant, primary, Shift("Them") with
        {
            Affiliation = "Subconsultant",
            SubconsultantId = theirSubconsultant,
        });

        added.Outcome.Should().Be(IncidentOutcome.Invalid);
        added.Refusal.Should().NotContain("Their Person");
    }

    [Fact]
    public async Task AddShiftAsync_OurOwnStaff_NamingARegisterEntry_IsInvalid()
    {
        // Our own staff are not in the §18 register: naming an entry for one is a mistake either way.

        IncidentChange<OnCallShiftView> added = await sut.AddShiftAsync(tenant, primary, Shift("Anna") with
        {
            SubconsultantId = anna,
        });

        added.Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    // "0" rather than "1": Enum.TryParse would read "0" as Employee, a shift that would then go in,
    // where "1" reads as Subconsultant and is refused anyway for naming nobody from the register.
    [Theory]
    [InlineData("Contractor")]
    [InlineData("0")]
    public async Task AddShiftAsync_AnAffiliationThatIsNotOne_IsInvalid(string affiliation)
    {
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { Affiliation = affiliation }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    [Fact]
    public async Task AddShiftAsync_EndingBeforeItStarts_OrWithoutTimes_IsInvalid()
    {
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { EndsAt = now.AddHours(1), StartsAt = now.AddHours(2) }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { StartsAt = null }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { EndsAt = null }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    [Fact]
    public async Task AddShiftAsync_WithoutAName_OrWithANonsenseAddress_OrTooLong_IsInvalid()
    {
        (await sut.AddShiftAsync(tenant, primary, Shift(" ")))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { AssigneeEmail = "not an address" }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.AddShiftAsync(tenant, primary, Shift(new string('e', 201))))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { AssigneePhone = new string('7', 65) }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
        (await sut.AddShiftAsync(tenant, primary, Shift("Eve") with { Notes = new string('n', 1001) }))
            .Outcome.Should().Be(IncidentOutcome.Invalid);

        db.OnCallShifts.AsNoTracking().Count(sh => sh.ScheduleId == primary).Should().Be(2);
    }

    [Fact]
    public async Task AddShiftAsync_ToAStrangersSchedule_IsNotFound()
    {
        (await sut.AddShiftAsync(tenant, theirSchedule, Shift("Eve")))
            .Outcome.Should().Be(IncidentOutcome.NotFound);
        db.OnCallShifts.AsNoTracking().Count(sh => sh.ScheduleId == theirSchedule).Should().Be(1);
    }

    [Fact]
    public async Task DeleteShiftAsync_OursGoes_AStrangersIsNotFound()
    {
        (await sut.DeleteShiftAsync(tenant, bosShift)).Outcome.Should().Be(IncidentOutcome.Done);
        (await sut.DeleteShiftAsync(tenant, theirShift)).Outcome.Should().Be(IncidentOutcome.NotFound);

        db.OnCallShifts.AsNoTracking().Should().NotContain(sh => sh.Id == bosShift);
        db.OnCallShifts.AsNoTracking().Should().Contain(sh => sh.Id == theirShift);
    }

    // ── Handover ──

    [Fact]
    public async Task RecordHandoverAsync_WritesTheNote_AndNothingClearsIt()
    {
        IncidentChange<OnCallShiftView> written = await sut.RecordHandoverAsync(tenant, alicesShift, "  INC-42 still open; rang Bo.  ");

        written.Outcome.Should().Be(IncidentOutcome.Done);
        written.Value!.HandoverNotes.Should().Be("INC-42 still open; rang Bo.");

        IncidentChange<OnCallShiftView> cleared = await sut.RecordHandoverAsync(tenant, alicesShift, null);
        cleared.Value!.HandoverNotes.Should().BeNull();
    }

    [Fact]
    public async Task RecordHandoverAsync_TooLong_IsInvalid()
    {
        (await sut.RecordHandoverAsync(tenant, alicesShift, new string('h', 2001)))
            .Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    [Fact]
    public async Task RecordHandoverAsync_AStrangersShift_IsNotFound_AndUntouched()
    {
        (await sut.RecordHandoverAsync(tenant, theirShift, "planted")).Outcome.Should().Be(IncidentOutcome.NotFound);
        db.OnCallShifts.AsNoTracking().Single(sh => sh.Id == theirShift).HandoverNotes.Should().BeNull();
    }

    // ── The story ──

    private NewOnCallShift Shift(string name) =>
        new NewOnCallShift(name, null, null, null, null, null, now.AddDays(2), now.AddDays(2).AddHours(8), null);

    private void Seed()
    {
        DateTime longAgo = now.AddYears(-1);

        db.Tenants.Add(new Tenant { Id = tenant, Name = "ENTIT", Slug = $"entit-{tenant:N}" });
        db.Tenants.Add(new Tenant { Id = stranger, Name = "Other", Slug = $"other-{stranger:N}" });
        db.SaveChanges();

        db.OnCallSchedules.Add(new OnCallSchedule { Id = primary, TenantId = tenant, Name = "Primary", Description = "Business hours" });
        db.OnCallSchedules.Add(new OnCallSchedule { Id = weekend, TenantId = tenant, Name = "Weekend", IsEnabled = false });
        db.OnCallSchedules.Add(new OnCallSchedule { Id = theirSchedule, TenantId = stranger, Name = "Their rota" });
        db.SaveChanges();

        db.OnCallShifts.Add(new OnCallShift
        {
            Id = alicesShift, ScheduleId = primary, AssigneeName = "Alice", AssigneeEmail = "alice@entit.se",
            AssigneePhone = "+46 70 123 45 67", AssigneeTeamsHandle = "alice@entit.se",
            StartsAt = now.AddHours(-2), EndsAt = now.AddHours(6), HandoverNotes = "Disk alarm on prod-1 is known.",
        });
        db.OnCallShifts.Add(new OnCallShift
        {
            Id = bosShift, ScheduleId = primary, AssigneeName = "Bo", StartsAt = now.AddDays(1), EndsAt = now.AddDays(1).AddHours(8),
        });
        db.OnCallShifts.Add(new OnCallShift
        {
            Id = carlsShift, ScheduleId = weekend, AssigneeName = "Carl", StartsAt = now.AddHours(-1), EndsAt = now.AddHours(5),
        });
        db.OnCallShifts.Add(new OnCallShift
        {
            Id = theirShift, ScheduleId = theirSchedule, AssigneeName = "Their Person", StartsAt = now.AddHours(-1), EndsAt = now.AddHours(5),
        });

        db.Subconsultants.Add(new Subconsultant
        {
            Id = anna, TenantId = tenant, Name = "Anna Berg", Email = "anna@partner.example",
            ConfidentialitySignedAt = longAgo, DataProcessingBoundAt = longAgo, NotifiedAt = longAgo, ApprovedAt = longAgo,
        });
        db.Subconsultants.Add(new Subconsultant
        {
            Id = dan, TenantId = tenant, Name = "Dan Ek", Email = "dan@partner.example",
        });
        db.Subconsultants.Add(new Subconsultant
        {
            Id = theirSubconsultant, TenantId = stranger, Name = "Their Person", Email = "them@partner.example",
            ConfidentialitySignedAt = longAgo, DataProcessingBoundAt = longAgo, NotifiedAt = longAgo, ApprovedAt = longAgo,
        });
        db.SaveChanges();
    }
}
