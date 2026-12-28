using Microsoft.EntityFrameworkCore;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.Support;

namespace EntKube.Web.Services;

/// <summary>A stretch of a support window that no shift covers.</summary>
/// <param name="From">Start of the uncovered stretch.</param>
/// <param name="To">End of it.</param>
public readonly record struct CoverageGap(DateTime From, DateTime To)
{
    public TimeSpan Duration => To - From;
}

/// <summary>Where a subconsultant stands against §18's approval process.</summary>
public enum SubconsultantApproval
{
    /// <summary>Not yet notified to the customer, so not usable.</summary>
    NotNotified = 0,

    /// <summary>Notified, and the ten working days have not run out.</summary>
    AwaitingResponse = 1,

    /// <summary>Approved — either explicitly, or by the customer not objecting in time.</summary>
    Approved = 2,

    /// <summary>The customer objected. §18 says approval may not be unreasonably withheld.</summary>
    Objected = 3,
}

public class OnCallService(IDbContextFactory<SupportDbContext> dbFactory)
{
    /// <summary>
    /// The working days §18 gives the customer to object to a subconsultant before the
    /// notification counts as accepted.
    /// </summary>
    public const int SubconsultantObjectionWorkingDays = 10;

    /// <summary>
    /// Whoever is on call at a given instant, across every enabled schedule in the tenant.
    /// More than one is normal: a rotation per window, or a handover overlap.
    /// </summary>
    public async Task<List<OnCallShift>> WhoIsOnCallAsync(
        Guid tenantId, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        return await db.OnCallShifts
            .Include(sh => sh.Schedule)
            .Include(sh => sh.Subconsultant)
            .AsNoTracking()
            .Where(sh => sh.Schedule.TenantId == tenantId
                         && sh.Schedule.IsEnabled
                         && sh.StartsAt <= at
                         && sh.EndsAt > at)
            .OrderBy(sh => sh.Schedule.Name)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Stretches of a schedule's support window that nobody is rostered for.
    ///
    /// <para>§10.1.1 sells S3 and S4 as a staffed on-call rotation, and the window fee for S4
    /// is 95 000 kr a month for availability rather than output. Discovering a hole in the
    /// roster when an incident lands in it is the expensive way to find out.</para>
    ///
    /// <para>A schedule with no <see cref="OnCallSchedule.Covers"/> has nothing to be
    /// measured against and reports no gaps.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose schedule. A gap list is where another tenant's rota is uncovered — the hours nobody
    /// is on call. <c>WhoIsOnCallAsync</c> and <c>GetSchedulesAsync</c> beside it have always
    /// taken a tenant.
    /// </param>
    public async Task<List<CoverageGap>> GetCoverageGapsAsync(
        Guid tenantId, Guid scheduleId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        OnCallSchedule? schedule = await db.OnCallSchedules
            .Include(s => s.Shifts)
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == scheduleId && s.TenantId == tenantId, ct);

        if (schedule?.Covers is not SupportWindow window)
        {
            return [];
        }

        List<(DateTime From, DateTime To)> shifts = [.. schedule.Shifts
            .Where(sh => sh.EndsAt > from && sh.StartsAt < to)
            .Select(sh => (sh.StartsAt, sh.EndsAt))
            .OrderBy(sh => sh.StartsAt)];

        List<CoverageGap> gaps = [];

        foreach ((DateTime openFrom, DateTime openTo) in
                 BusinessCalendar.OpenSpansBetween(from, to, window))
        {
            DateTime cursor = openFrom;

            foreach ((DateTime shiftFrom, DateTime shiftTo) in shifts)
            {
                if (shiftTo <= cursor)
                {
                    continue;
                }

                if (shiftFrom >= openTo)
                {
                    break;
                }

                if (shiftFrom > cursor)
                {
                    gaps.Add(new CoverageGap(cursor, shiftFrom < openTo ? shiftFrom : openTo));
                }

                if (shiftTo > cursor)
                {
                    cursor = shiftTo;
                }

                if (cursor >= openTo)
                {
                    break;
                }
            }

            if (cursor < openTo)
            {
                gaps.Add(new CoverageGap(cursor, openTo));
            }
        }

        return gaps;
    }

    // ---- The §18 register ----------------------------------------------------------------

    public async Task<List<Subconsultant>> GetSubconsultantsAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        return await db.Subconsultants.AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .OrderByDescending(c => c.IsActive)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
    }

    /// <param name="tenantId">
    /// Whose register. ⚠️ This takes a whole entity from the caller, so <c>subconsultant.TenantId</c>
    /// is whatever was posted and cannot be the authority — and the update path calls
    /// <c>Update()</c>, which writes every column including <c>TenantId</c> and <c>CustomerId</c>.
    /// Unchecked, that moves a row out of another tenant's §18 register and into ours, carrying
    /// its recorded approvals with it.
    /// </param>
    public async Task<Subconsultant> SaveSubconsultantAsync(
        Guid tenantId, Subconsultant subconsultant, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        if (subconsultant.Id != Guid.Empty
            && !await db.Subconsultants.AnyAsync(
                c => c.Id == subconsultant.Id && c.TenantId == tenantId, ct))
        {
            throw new InvalidOperationException(
                "That subconsultant does not belong to this tenant.");
        }

        subconsultant.TenantId = tenantId;
        subconsultant.UpdatedAt = DateTime.UtcNow;

        if (subconsultant.Id == Guid.Empty)
        {
            subconsultant.Id = Guid.NewGuid();
            db.Subconsultants.Add(subconsultant);
        }
        else
        {
            db.Subconsultants.Update(subconsultant);
        }

        await db.SaveChangesAsync(ct);
        return subconsultant;
    }

    /// <summary>
    /// The subconsultants a customer is entitled to see — those engaged for them, and
    /// those engaged across the tenant who could therefore work on their systems.
    ///
    /// <para>§18 requires a current list available on request. Asking is the customer's
    /// right; making them ask is a choice, and not an obviously good one when the list is
    /// already here.</para>
    /// </summary>
    public async Task<List<Subconsultant>> GetSubconsultantsForCustomerAsync(
        Guid tenantId, Guid customerId, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        return await db.Subconsultants.AsNoTracking()
            .Where(c => c.TenantId == tenantId
                        && (c.CustomerId == null || c.CustomerId == customerId))
            .OrderByDescending(c => c.IsActive)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Records the customer's approval of a subconsultant. §18 makes this explicit approval;
    /// silence for ten working days does the same thing on its own.
    /// </summary>
    /// <param name="tenantId">Whose subconsultant.</param>
    /// <param name="customerId">
    /// Which customer is approving. The predicate below <b>mirrors
    /// <see cref="GetSubconsultantsForCustomerAsync"/> exactly</b> — tenant, plus the row being
    /// either tenant-wide or this customer's — so a customer can only record a decision about a
    /// subconsultant the list actually showed them.
    ///
    /// <para>⚠️ This took a bare id while the list two lines above it in
    /// <c>CustomerSubconsultantsPanel</c> was already passing
    /// <c>Customer.TenantId</c> and <c>Customer.Id</c>. §18 makes this a contractual record of
    /// sub-processor consent, so an unscoped write let one customer record an approval — or an
    /// objection, with a reason in their words — against another tenant's subconsultant.</para>
    /// </param>
    public async Task ApproveSubconsultantAsync(
        Guid tenantId, Guid customerId, Guid id, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        Subconsultant? person = await db.Subconsultants
            .FirstOrDefaultAsync(
                c => c.Id == id && c.TenantId == tenantId
                  && (c.CustomerId == null || c.CustomerId == customerId), ct);

        if (person is null)
        {
            return;
        }

        person.ApprovedAt = at;
        person.ObjectedAt = null;
        person.ObjectionReason = null;
        person.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Records the customer's objection, with the reason.
    ///
    /// <para>§18 says approval may not be unreasonably withheld, which makes the reason the
    /// substance of the objection rather than a note attached to it — it is what the
    /// objection would be argued against. So it is required.</para>
    /// </summary>
    /// <param name="tenantId">Whose subconsultant.</param>
    /// <param name="customerId">
    /// Which customer is approving. The predicate below <b>mirrors
    /// <see cref="GetSubconsultantsForCustomerAsync"/> exactly</b> — tenant, plus the row being
    /// either tenant-wide or this customer's — so a customer can only record a decision about a
    /// subconsultant the list actually showed them.
    ///
    /// <para>⚠️ This took a bare id while the list two lines above it in
    /// <c>CustomerSubconsultantsPanel</c> was already passing
    /// <c>Customer.TenantId</c> and <c>Customer.Id</c>. §18 makes this a contractual record of
    /// sub-processor consent, so an unscoped write let one customer record an approval — or an
    /// objection, with a reason in their words — against another tenant's subconsultant.</para>
    /// </param>
    public async Task ObjectToSubconsultantAsync(
        Guid tenantId, Guid customerId, Guid id, string reason, DateTime at,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException(
                "§18 allows an objection with a reason; approval may not be unreasonably withheld.",
                nameof(reason));
        }

        using SupportDbContext db = dbFactory.CreateDbContext();

        Subconsultant? person = await db.Subconsultants
            .FirstOrDefaultAsync(
                c => c.Id == id && c.TenantId == tenantId
                  && (c.CustomerId == null || c.CustomerId == customerId), ct);

        if (person is null)
        {
            return;
        }

        person.ObjectedAt = at;
        person.ObjectionReason = reason.Trim();
        person.ApprovedAt = null;
        person.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// When §18's objection period runs out — ten working days after the customer was
    /// notified. Null when no notification has been sent.
    /// </summary>
    public static DateTime? ObjectionDeadline(Subconsultant subconsultant) =>
        subconsultant.NotifiedAt is DateTime notified
            ? BusinessCalendar.WorkingDaysDeadline(notified, SubconsultantObjectionWorkingDays)
            : null;

    /// <summary>
    /// Where a subconsultant stands under §18. Approval is tacit: once ten working days
    /// have passed without an objection, they count as approved.
    /// </summary>
    public static SubconsultantApproval ApprovalStatus(Subconsultant subconsultant, DateTime asOf)
    {
        if (subconsultant.ObjectedAt is not null)
        {
            return SubconsultantApproval.Objected;
        }

        if (subconsultant.ApprovedAt is not null)
        {
            return SubconsultantApproval.Approved;
        }

        if (subconsultant.NotifiedAt is null)
        {
            return SubconsultantApproval.NotNotified;
        }

        return ObjectionDeadline(subconsultant) <= asOf
            ? SubconsultantApproval.Approved
            : SubconsultantApproval.AwaitingResponse;
    }

    /// <summary>
    /// Whether §18 and §24 both allow this person into the customer's environments: bound
    /// by confidentiality, bound by data-processing terms, and approved.
    /// </summary>
    public static bool MayAccessCustomerEnvironments(Subconsultant subconsultant, DateTime asOf) =>
        subconsultant.IsActive
        && subconsultant.ConfidentialitySignedAt is not null
        && subconsultant.DataProcessingBoundAt is not null
        && ApprovalStatus(subconsultant, asOf) == SubconsultantApproval.Approved;

    public async Task<List<OnCallSchedule>> GetSchedulesAsync(Guid tenantId, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        return await db.OnCallSchedules
            .Include(s => s.Shifts.OrderBy(sh => sh.StartsAt))
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
    }

    /// <param name="tenantId">
    /// Whose schedule. The shifts come with it: who is on call, their phone number and their
    /// handover notes.
    /// </param>
    public async Task<OnCallSchedule?> GetScheduleAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        return await db.OnCallSchedules
            .Include(s => s.Shifts.OrderBy(sh => sh.StartsAt))
            .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
    }

    public async Task<Guid> CreateScheduleAsync(Guid tenantId, string name, string? description, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        // Two rotas under one name cannot be told apart on the page or in a page-out.
        if (await db.OnCallSchedules.AnyAsync(OnCallSchedule.TenantScheduleNamed(tenantId, name), ct))
        {
            throw new InvalidOperationException(OnCallSchedule.NameTaken(name));
        }

        OnCallSchedule schedule = new()
        {
            TenantId = tenantId,
            Name = name,
            Description = description
        };
        db.OnCallSchedules.Add(schedule);
        await db.SaveChangesAsync(ct);
        return schedule.Id;
    }

    /// <param name="tenantId">
    /// Whose schedule. <c>IsEnabled</c> is the sharp field — a disabled schedule is skipped by
    /// <c>WhoIsOnCallAsync</c> and <c>GetCurrentOnCallAsync</c>, so switching off a stranger's
    /// rota means nobody is found on call when their alert fires.
    /// </param>
    public async Task UpdateScheduleAsync(
        Guid tenantId, Guid id, string name, string? description, bool isEnabled,
        CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        OnCallSchedule? schedule = await db.OnCallSchedules
            .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
        if (schedule is null) return;

        // Renaming onto another of the tenant's schedules is refused as creating one would be.
        bool nameTaken = await db.OnCallSchedules
            .Where(s => s.Id != id)
            .AnyAsync(OnCallSchedule.TenantScheduleNamed(tenantId, name), ct);

        if (nameTaken)
        {
            throw new InvalidOperationException(OnCallSchedule.NameTaken(name));
        }

        schedule.Name = name;
        schedule.Description = description;
        schedule.IsEnabled = isEnabled;
        await db.SaveChangesAsync(ct);
    }

    /// <param name="tenantId">Whose schedule. The cascade takes its shifts.</param>
    public async Task DeleteScheduleAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        OnCallSchedule? schedule = await db.OnCallSchedules
            .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
        if (schedule is not null) db.OnCallSchedules.Remove(schedule);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Puts somebody on the roster.
    /// </summary>
    /// <param name="assigneePhone">
    /// How to actually reach them. The roster carried a name and an address for a long
    /// time, while the entity's own comment observed that at three in the morning an
    /// address is not a way to reach a person — which was true, and there was no field on
    /// the form to do anything about it.
    /// </param>
    /// <param name="assigneeTeamsHandle">§14.3 makes Teams a contact channel for P1 and P2.</param>
    /// <param name="subconsultantId">
    /// Whoever is covering, when it is not our own staff. §18 requires them to be in the
    /// register, bound by §17's terms and approved before they go near the customer's
    /// environments — <see cref="MayAccessCustomerEnvironments"/> is that test, and this
    /// refuses rather than quietly rostering somebody who fails it.
    /// </param>
    /// <param name="tenantId">
    /// Whose schedule and whose subconsultant. ⚠️ Both, because the §18 gate below reads the
    /// subconsultant's approval record: with the lookup unscoped, that gate was evaluated against
    /// <em>another tenant's</em> register, so a person they had approved could be rostered onto
    /// our rota — or ours onto theirs — on the strength of a consent nobody here ever obtained.
    /// </param>
    /// <returns>The new shift's id.</returns>
    public async Task<Guid> AddShiftAsync(
        Guid tenantId, Guid scheduleId, string assigneeName, string? assigneeEmail,
        DateTime startsAt, DateTime endsAt, string? notes,
        string? assigneePhone = null,
        string? assigneeTeamsHandle = null,
        OnCallAffiliation affiliation = OnCallAffiliation.Employee,
        Guid? subconsultantId = null,
        CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        if (!await db.OnCallSchedules.AnyAsync(s => s.Id == scheduleId && s.TenantId == tenantId, ct))
        {
            throw new InvalidOperationException("That schedule does not belong to this tenant.");
        }

        // Cover from outside our own staff names who, from the register. Without a name the
        // §18 gate below has nobody to ask about, and a shift marked "subconsultant" naming
        // nobody went straight past it.
        if (affiliation != OnCallAffiliation.Employee && subconsultantId is null)
        {
            throw new InvalidOperationException(
                "Somebody covering who is not our own staff must be picked from the subconsultant "
                + "register, so §18 can be checked before they take the shift.");
        }

        if (subconsultantId is Guid id)
        {
            Subconsultant? person = await db.Subconsultants
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, ct)
                ?? throw new InvalidOperationException("That subconsultant is not registered.");

            if (!MayAccessCustomerEnvironments(person, startsAt))
            {
                throw new InvalidOperationException(
                    $"§18 does not yet allow {person.Name} into the customer's environments. "
                    + "They must be bound by confidentiality and data-processing terms and "
                    + "approved by the customer before taking a shift.");
            }
        }

        OnCallShift shift = new OnCallShift
        {
            ScheduleId = scheduleId,
            AssigneeName = assigneeName,
            AssigneeEmail = assigneeEmail,
            AssigneePhone = assigneePhone,
            AssigneeTeamsHandle = assigneeTeamsHandle,
            Affiliation = affiliation,
            SubconsultantId = subconsultantId,
            StartsAt = startsAt,
            EndsAt = endsAt,
            Notes = notes
        };

        db.OnCallShifts.Add(shift);
        await db.SaveChangesAsync(ct);

        return shift.Id;
    }

    /// <summary>
    /// What is running hot as a shift ends, written by whoever is handing over.
    ///
    /// <para>The field and the place it is displayed have existed from the start; nothing
    /// could write to it. A handover note is the one thing the next person actually needs
    /// and the one thing a rota cannot infer — which incident is still live, what was tried
    /// at two in the morning, who has already been rung.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose shift. ⚠️ <c>OnCallShift</c> has no <c>TenantId</c>, so the scope runs shift →
    /// schedule. A handover note names the live incident and what has been tried, which is both
    /// worth reading and worth corrupting: the next person on call acts on it.
    /// </param>
    public async Task RecordHandoverAsync(
        Guid tenantId, Guid shiftId, string? notes, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();

        OnCallShift? shift = await db.OnCallShifts
            .FirstOrDefaultAsync(sh => sh.Id == shiftId && sh.Schedule.TenantId == tenantId, ct);

        if (shift is null)
        {
            return;
        }

        shift.HandoverNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        await db.SaveChangesAsync(ct);
    }

    /// <param name="tenantId">
    /// Whose shift — the scope runs shift → schedule. Deleting one leaves an hour of their rota
    /// with nobody on it.
    /// </param>
    public async Task DeleteShiftAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        OnCallShift? shift = await db.OnCallShifts
            .FirstOrDefaultAsync(sh => sh.Id == id && sh.Schedule.TenantId == tenantId, ct);
        if (shift is not null) db.OnCallShifts.Remove(shift);
        await db.SaveChangesAsync(ct);
    }

    public async Task<OnCallShift?> GetCurrentOnCallAsync(Guid tenantId, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        DateTime now = DateTime.UtcNow;
        return await db.OnCallShifts
            .Include(sh => sh.Schedule)
            .Where(sh => sh.Schedule.TenantId == tenantId
                      && sh.Schedule.IsEnabled
                      && sh.StartsAt <= now
                      && sh.EndsAt >= now)
            .OrderBy(sh => sh.Schedule.Name)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<List<OnCallShift>> GetUpcomingShiftsAsync(Guid tenantId, int days = 7, CancellationToken ct = default)
    {
        using SupportDbContext db = dbFactory.CreateDbContext();
        DateTime now = DateTime.UtcNow;
        DateTime horizon = now.AddDays(days);
        return await db.OnCallShifts
            .Include(sh => sh.Schedule)
            .Where(sh => sh.Schedule.TenantId == tenantId
                      && sh.Schedule.IsEnabled
                      && sh.StartsAt <= horizon
                      && sh.EndsAt >= now)
            .OrderBy(sh => sh.StartsAt)
            .Take(10)
            .ToListAsync(ct);
    }
}
