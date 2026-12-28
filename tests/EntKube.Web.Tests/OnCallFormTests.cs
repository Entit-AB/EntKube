using System.Security.Claims;
using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// The on-call page's own forms: what a person can put on the roster, and whether a rota
/// can be taken out of service.
///
/// <para>⚠️ Commit e3a59371 taught <c>AddShiftAsync</c> a phone number, a Teams handle, who is
/// covering and which registered subconsultant, and taught the page to <em>show</em> all four
/// and to work out the "covered by" picker's choices. The form never got the fields. Every
/// shift added on the page carried a name and an address and nothing else, the §18 picker
/// was computed and never drawn, and the phone number the jour is rung on at three in the
/// morning could not be typed anywhere. Likewise the page showed a "Disabled" badge on a
/// schedule, a state that takes a rota out of "who is on call", and offered no way to
/// reach it.</para>
/// </summary>
public class OnCallFormTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid scheduleId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Everything;

    public OnCallFormTests()
    {
        Services.AddCascadingValue(_ => permissions);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.SaveChanges();
        db.OnCallSchedules.Add(new OnCallSchedule { Id = scheduleId, TenantId = tenantId, Name = "Primary On-Call" });
        db.SaveChanges();

        TestDbContextFactory factory = new(connection);
        Services.AddSingleton(new OnCallService(factory));
        Services.AddSingleton(new ToastService());
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    // ───────────────────────────── Adding a shift ─────────────────────────────

    [Fact]
    public async Task A_shift_added_on_the_page_carries_a_phone_number_and_a_Teams_handle()
    {
        IRenderedComponent<OnCallTab> tab = await OpenTheShiftFormAsync();

        tab.Find("input[placeholder='Alice Smith']").Change("Alice Smith");
        tab.Find("#shiftPhone").Change("+46 70 123 45 67");
        tab.Find("#shiftTeams").Change("alice@entit.se");
        await tab.InvokeAsync(() => tab.Find(".bg-light form").Submit());

        OnCallShift shift = TheOnlyShift();
        shift.AssigneePhone.Should().Be("+46 70 123 45 67");
        shift.AssigneeTeamsHandle.Should().Be("alice@entit.se");
        shift.Affiliation.Should().Be(OnCallAffiliation.Employee);
    }

    [Fact]
    public async Task A_shift_can_be_covered_by_a_subconsultant_the_agreement_allows()
    {
        Subconsultant anna = Registered("Anna Berg", cleared: true);
        IRenderedComponent<OnCallTab> tab = await OpenTheShiftFormAsync();

        tab.Find("input[placeholder='Alice Smith']").Change("Anna Berg");
        tab.Find("#shiftAffiliation").Change(nameof(OnCallAffiliation.Subconsultant));
        tab.Find("#shiftSubconsultant").Change(anna.Id.ToString());
        await tab.InvokeAsync(() => tab.Find(".bg-light form").Submit());

        OnCallShift shift = TheOnlyShift();
        shift.Affiliation.Should().Be(OnCallAffiliation.Subconsultant);
        shift.SubconsultantId.Should().Be(anna.Id);
    }

    [Fact]
    public async Task The_picker_offers_only_those_the_agreement_allows_and_counts_the_rest()
    {
        Registered("Anna Berg", cleared: true);
        Registered("Bo Ek", cleared: false);
        IRenderedComponent<OnCallTab> tab = await OpenTheShiftFormAsync();

        tab.Find("#shiftAffiliation").Change(nameof(OnCallAffiliation.Subconsultant));

        string offered = tab.Find("#shiftSubconsultant").TextContent;
        offered.Should().Contain("Anna Berg");
        offered.Should().NotContain("Bo Ek");
        tab.Markup.Should().Contain("1 more in the register");
    }

    [Fact]
    public async Task Somebody_covering_who_is_not_our_staff_must_be_picked_from_the_register()
    {
        // "Subconsultant" with nobody picked would be a shift §18 was never asked about.

        Registered("Anna Berg", cleared: true);
        IRenderedComponent<OnCallTab> tab = await OpenTheShiftFormAsync();

        tab.Find("input[placeholder='Alice Smith']").Change("Anna Berg");
        tab.Find("#shiftAffiliation").Change(nameof(OnCallAffiliation.Subconsultant));
        await tab.InvokeAsync(() => tab.Find(".bg-light form").Submit());

        db.OnCallShifts.AsNoTracking().Should().BeEmpty();
        tab.Markup.Should().Contain("Pick who is covering from the subconsultant register");
    }

    // ───────────────────────────── Switching a schedule off and on ─────────────────────────────

    [Fact]
    public async Task A_schedule_can_be_switched_off_and_on_again()
    {
        IRenderedComponent<OnCallTab> tab = await OpenTheScheduleAsync();

        await ClickAsync(tab, "Switch off");
        tab.WaitForAssertion(() => IsEnabled().Should().BeFalse());

        await ClickAsync(tab, "Switch on");
        tab.WaitForAssertion(() => IsEnabled().Should().BeTrue());
    }

    [Fact]
    public async Task Working_incidents_is_not_enough_to_switch_a_rota_off()
    {
        // A switched-off schedule is skipped by "who is on call": nobody on it is paged. That
        // is the same level as deleting it.

        permissions = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Incidents] = AccessLevel.Edit,
        });
        IRenderedComponent<OnCallTab> tab = await OpenTheScheduleAsync();

        await ClickAsync(tab, "Switch off");

        IsEnabled().Should().BeTrue();
    }

    // ───────────────────────────── Naming a schedule ─────────────────────────────

    [Fact]
    public async Task A_schedule_name_the_tenant_already_uses_is_refused_in_words()
    {
        // The unique index on (TenantId, Name) refused it, and the page passed on the database's
        // own "see the inner exception". On Postgres the index is case-sensitive, so "primary
        // on-call" went in beside "Primary On-Call" — two rotas nobody can tell apart.

        IRenderedComponent<OnCallTab> tab = Render<OnCallTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Primary On-Call"));

        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Contains("New Schedule")).Click());
        tab.Find("input[placeholder='Primary On-Call']").Change("primary on-call");
        await tab.InvokeAsync(() => tab.Find("form").Submit());

        db.OnCallSchedules.AsNoTracking().Count(s => s.TenantId == tenantId).Should().Be(1);
        Services.GetRequiredService<ToastService>().Toasts
            .Should().Contain(t => t.Message.Contains("already has an on-call schedule called \"primary on-call\""));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private async Task<IRenderedComponent<OnCallTab>> OpenTheScheduleAsync()
    {
        IRenderedComponent<OnCallTab> tab = Render<OnCallTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Primary On-Call"));

        await tab.InvokeAsync(() => tab.Find(".card-header").Click());

        return tab;
    }

    private async Task<IRenderedComponent<OnCallTab>> OpenTheShiftFormAsync()
    {
        IRenderedComponent<OnCallTab> tab = await OpenTheScheduleAsync();
        await ClickAsync(tab, "Add Shift");
        tab.WaitForAssertion(() => tab.FindAll("input[placeholder='Alice Smith']").Should().ContainSingle());

        return tab;
    }

    private static Task ClickAsync(IRenderedComponent<OnCallTab> tab, string text) =>
        tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Trim() == text).Click());

    private OnCallShift TheOnlyShift()
    {
        List<OnCallShift> shifts = db.OnCallShifts.AsNoTracking().ToList();
        shifts.Should().ContainSingle("the form was filled in and submitted once");

        return shifts[0];
    }

    private bool IsEnabled() =>
        db.OnCallSchedules.AsNoTracking().Single(s => s.Id == scheduleId).IsEnabled;

    private Subconsultant Registered(string name, bool cleared)
    {
        DateTime longAgo = DateTime.UtcNow.AddYears(-1);
        Subconsultant person = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            Email = $"{name.Split(' ')[0].ToLowerInvariant()}@partner.example",
            ConfidentialitySignedAt = cleared ? longAgo : null,
            DataProcessingBoundAt = cleared ? longAgo : null,
            NotifiedAt = cleared ? longAgo : null,
            ApprovedAt = cleared ? longAgo : null,
        };

        db.Subconsultants.Add(person);
        db.SaveChanges();

        return person;
    }

    private sealed class SignedInAs : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "anna"), new Claim(ClaimTypes.NameIdentifier, "user-anna")], "test"))));
    }
}
