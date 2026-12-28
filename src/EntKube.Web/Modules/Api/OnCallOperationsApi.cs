using System.ComponentModel.DataAnnotations;
using EntKube.Contracts.Support;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Support's implementation of <see cref="IOnCallOperations"/>: the On-Call page, for a caller
/// that has no page.
///
/// <para>The story: an agent keeps the tenant's rota. Every schedule and shift it names must be
/// the tenant's own; a stranger's is "not found", whether it is read, changed or deleted. Shifts
/// have no tenant of their own, so a shift is the tenant's when its schedule is.</para>
///
/// <para>What is checked is what the page's forms check: a schedule name of 1 to 100 characters
/// and a description of up to 500, an assignee name of 1 to 200, a real e-mail address, notes of
/// up to 1000, and a shift that ends after it starts. Someone covering who is not our own staff
/// is named from the §18 register, and the service refuses them when the agreement does not yet
/// allow them near the customer's environments. Times are UTC.</para>
/// </summary>
public sealed class OnCallOperationsApi(
    IDbContextFactory<SupportDbContext> dbFactory,
    OnCallService onCall) : IOnCallOperations
{
    private const int MaxScheduleName = 100;
    private const int MaxDescription = 500;
    private const int MaxAssigneeName = 200;
    private const int MaxPhone = 64;
    private const int MaxTeamsHandle = 256;
    private const int MaxNotes = 1000;
    private const int MaxHandover = 2000;

    // ── Reading ──

    public async Task<IReadOnlyList<OnCallScheduleView>> ListAsync(Guid tenantId, CancellationToken ct = default)
    {
        List<OnCallSchedule> schedules = await onCall.GetSchedulesAsync(tenantId, ct);

        return [.. schedules.Select(View)];
    }

    public async Task<OnCallScheduleView?> GetAsync(Guid tenantId, Guid scheduleId, CancellationToken ct = default)
    {
        OnCallSchedule? schedule = await onCall.GetScheduleAsync(tenantId, scheduleId, ct);

        return schedule is null ? null : View(schedule);
    }

    public async Task<IReadOnlyList<OnCallShiftView>> NowAsync(Guid tenantId, CancellationToken ct = default)
    {
        // The same question the platform asks when it pages: switched-off schedules are passed over.
        List<OnCallShift> shifts = await onCall.WhoIsOnCallAsync(tenantId, DateTime.UtcNow, ct);

        return [.. shifts.Select(View)];
    }

    // ── Schedules ──

    public async Task<IncidentChange<OnCallScheduleView>> CreateScheduleAsync(
        Guid tenantId, NewOnCallSchedule schedule, CancellationToken ct = default)
    {
        string name = schedule.Name?.Trim() ?? "";
        string? description = Blank(schedule.Description);

        if (ScheduleProblem(name, description) is string problem)
        {
            return Invalid<OnCallScheduleView>(problem);
        }

        // A name the tenant already uses is refused before the service is asked, in its words.
        if (await ScheduleNameTakenAsync(tenantId, name, except: null, ct))
        {
            return Refused<OnCallScheduleView>(OnCallSchedule.NameTaken(name));
        }

        Guid id = await onCall.CreateScheduleAsync(tenantId, name, description, ct);

        return Done(View((await onCall.GetScheduleAsync(tenantId, id, ct))!));
    }

    public async Task<IncidentChange<OnCallScheduleView>> UpdateScheduleAsync(
        Guid tenantId, Guid scheduleId, OnCallScheduleChange change, CancellationToken ct = default)
    {
        OnCallSchedule? current = await onCall.GetScheduleAsync(tenantId, scheduleId, ct);

        if (current is null)
        {
            return IncidentChange<OnCallScheduleView>.NotFound;
        }

        // A field not given is left as it is. An empty description clears it; an empty name is
        // not a name.
        string name = change.Name is null ? current.Name : change.Name.Trim();
        string? description = change.Description is null ? current.Description : Blank(change.Description);
        bool isEnabled = change.IsEnabled ?? current.IsEnabled;

        if (ScheduleProblem(name, description) is string problem)
        {
            return Invalid<OnCallScheduleView>(problem);
        }

        if (await ScheduleNameTakenAsync(tenantId, name, except: scheduleId, ct))
        {
            return Refused<OnCallScheduleView>(OnCallSchedule.NameTaken(name));
        }

        await onCall.UpdateScheduleAsync(tenantId, scheduleId, name, description, isEnabled, ct);

        return Done(View((await onCall.GetScheduleAsync(tenantId, scheduleId, ct))!));
    }

    public async Task<IncidentChange> DeleteScheduleAsync(Guid tenantId, Guid scheduleId, CancellationToken ct = default)
    {
        if (await onCall.GetScheduleAsync(tenantId, scheduleId, ct) is null)
        {
            return IncidentChange.NotFound;
        }

        await onCall.DeleteScheduleAsync(tenantId, scheduleId, ct);

        return IncidentChange.Done;
    }

    // ── Shifts ──

    public async Task<IncidentChange<OnCallShiftView>> AddShiftAsync(
        Guid tenantId, Guid scheduleId, NewOnCallShift shift, CancellationToken ct = default)
    {
        // The schedule first: a stranger's is not found, whatever else is wrong with the request.
        if (await onCall.GetScheduleAsync(tenantId, scheduleId, ct) is null)
        {
            return IncidentChange<OnCallShiftView>.NotFound;
        }

        string name = shift.AssigneeName?.Trim() ?? "";
        string? email = Blank(shift.AssigneeEmail);
        string? phone = Blank(shift.AssigneePhone);
        string? teams = Blank(shift.AssigneeTeamsHandle);
        string? notes = Blank(shift.Notes);

        if (name.Length is 0 or > MaxAssigneeName)
        {
            return Invalid<OnCallShiftView>($"`assigneeName` is required, 1 to {MaxAssigneeName} characters.");
        }

        if (email is not null && !new EmailAddressAttribute().IsValid(email))
        {
            return Invalid<OnCallShiftView>("`assigneeEmail` is not an e-mail address.");
        }

        if (phone?.Length > MaxPhone || teams?.Length > MaxTeamsHandle || notes?.Length > MaxNotes)
        {
            return Invalid<OnCallShiftView>(
                $"`assigneePhone` is at most {MaxPhone} characters, `assigneeTeamsHandle` {MaxTeamsHandle} and `notes` {MaxNotes}.");
        }

        if (shift.StartsAt is not DateTime startsAt || shift.EndsAt is not DateTime endsAt)
        {
            return Invalid<OnCallShiftView>("`startsAt` and `endsAt` are required, in UTC.");
        }

        startsAt = Utc(startsAt);
        endsAt = Utc(endsAt);

        if (endsAt <= startsAt)
        {
            return Invalid<OnCallShiftView>("`endsAt` must be after `startsAt`.");
        }

        if (!TryAffiliation(shift.Affiliation, out OnCallAffiliation affiliation))
        {
            return Invalid<OnCallShiftView>("`affiliation` is Employee, Subconsultant or Partner.");
        }

        // Who covers it. Our own staff are not in the register; anybody else is named from it,
        // and the entry must be this tenant's own. A stranger's entry is answered as one that
        // does not exist, without its name.
        if (affiliation == OnCallAffiliation.Employee && shift.SubconsultantId is not null)
        {
            return Invalid<OnCallShiftView>("`subconsultantId` is for cover that is not our own staff: set `affiliation` too.");
        }

        if (affiliation != OnCallAffiliation.Employee)
        {
            if (shift.SubconsultantId is not Guid subconsultantId)
            {
                return Invalid<OnCallShiftView>(
                    "Cover that is not our own staff names who, from the subconsultant register: `subconsultantId`.");
            }

            if (!await InTheRegisterAsync(tenantId, subconsultantId, ct))
            {
                return Invalid<OnCallShiftView>("`subconsultantId` is not in the tenant's subconsultant register.");
            }
        }

        // What is left to refuse is §18 itself: the person is registered, and the agreement
        // does not yet allow them near the customer's environments.
        Guid shiftId;

        try
        {
            shiftId = await onCall.AddShiftAsync(
                tenantId, scheduleId, name, email, startsAt, endsAt, notes,
                assigneePhone: phone,
                assigneeTeamsHandle: teams,
                affiliation: affiliation,
                subconsultantId: shift.SubconsultantId,
                ct: ct);
        }
        catch (InvalidOperationException refused)
        {
            return Refused<OnCallShiftView>(refused.Message);
        }

        return Done(View((await OwnShiftAsync(tenantId, shiftId, ct))!));
    }

    public async Task<IncidentChange> DeleteShiftAsync(Guid tenantId, Guid shiftId, CancellationToken ct = default)
    {
        if (await OwnShiftAsync(tenantId, shiftId, ct) is null)
        {
            return IncidentChange.NotFound;
        }

        await onCall.DeleteShiftAsync(tenantId, shiftId, ct);

        return IncidentChange.Done;
    }

    // ── Handover ──

    public async Task<IncidentChange<OnCallShiftView>> RecordHandoverAsync(
        Guid tenantId, Guid shiftId, string? notes, CancellationToken ct = default)
    {
        if (await OwnShiftAsync(tenantId, shiftId, ct) is null)
        {
            return IncidentChange<OnCallShiftView>.NotFound;
        }

        if (notes?.Trim().Length > MaxHandover)
        {
            return Invalid<OnCallShiftView>($"A handover note is at most {MaxHandover} characters.");
        }

        await onCall.RecordHandoverAsync(tenantId, shiftId, notes, ct);

        return Done(View((await OwnShiftAsync(tenantId, shiftId, ct))!));
    }

    // ── Helpers ──

    private static string? ScheduleProblem(string name, string? description)
    {
        if (name.Length is 0 or > MaxScheduleName)
        {
            return $"`name` is required, 1 to {MaxScheduleName} characters.";
        }

        if (description?.Length > MaxDescription)
        {
            return $"`description` is at most {MaxDescription} characters.";
        }

        return null;
    }

    private async Task<bool> ScheduleNameTakenAsync(Guid tenantId, string name, Guid? except, CancellationToken ct)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.OnCallSchedules
            .Where(s => except == null || s.Id != except)
            .AnyAsync(OnCallSchedule.TenantScheduleNamed(tenantId, name), ct);
    }

    private async Task<bool> InTheRegisterAsync(Guid tenantId, Guid subconsultantId, CancellationToken ct)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Subconsultants.AnyAsync(c => c.Id == subconsultantId && c.TenantId == tenantId, ct);
    }

    /// <summary>A shift of the tenant's own: shifts have no tenant, so the scope runs shift → schedule.</summary>
    private async Task<OnCallShift?> OwnShiftAsync(Guid tenantId, Guid shiftId, CancellationToken ct)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.OnCallShifts
            .AsNoTracking()
            .FirstOrDefaultAsync(sh => sh.Id == shiftId && sh.Schedule.TenantId == tenantId, ct);
    }

    /// <summary>
    /// An affiliation by name, Employee when none is given. Digits are refused: "1" would
    /// otherwise parse as Subconsultant.
    /// </summary>
    private static bool TryAffiliation(string? value, out OnCallAffiliation affiliation)
    {
        affiliation = OnCallAffiliation.Employee;

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return !char.IsDigit(value.Trim()[0])
            && Enum.TryParse(value.Trim(), ignoreCase: true, out affiliation)
            && Enum.IsDefined(affiliation);
    }

    /// <summary>A time as UTC. One given without an offset is taken to be UTC already.</summary>
    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static OnCallScheduleView View(OnCallSchedule schedule) => new OnCallScheduleView(
        schedule.Id,
        schedule.Name,
        schedule.Description,
        schedule.IsEnabled,
        schedule.CreatedAt,
        [.. schedule.Shifts.OrderBy(sh => sh.StartsAt).Select(View)]);

    private static OnCallShiftView View(OnCallShift shift) => new OnCallShiftView(
        shift.Id,
        shift.ScheduleId,
        shift.AssigneeName,
        shift.AssigneeEmail,
        shift.AssigneePhone,
        shift.AssigneeTeamsHandle,
        shift.Affiliation.ToString(),
        shift.SubconsultantId,
        shift.StartsAt,
        shift.EndsAt,
        shift.Notes,
        shift.HandoverNotes);

    private static IncidentChange<T> Done<T>(T value) where T : class =>
        new IncidentChange<T>(IncidentOutcome.Done, null, value);

    private static IncidentChange<T> Invalid<T>(string why) where T : class =>
        new IncidentChange<T>(IncidentOutcome.Invalid, why, null);

    private static IncidentChange<T> Refused<T>(string why) where T : class =>
        new IncidentChange<T>(IncidentOutcome.Refused, why, null);
}
