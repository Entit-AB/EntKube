using EntKube.Contracts.Support;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Support's implementation of <see cref="ISupportApi"/>, over its own module context.
///
/// <para>Unlike Delivery's, this one's tenancy is a column: <c>SlaTarget.TenantId</c> is set
/// directly and its customer and app are both optional, so there is no navigation to reach the
/// tenant through. That makes the predicate simple and makes forgetting it silent, which is why
/// it is the only query in the file and the filter is the first thing in it.</para>
/// </summary>
public sealed class SupportApi(IDbContextFactory<SupportDbContext> dbFactory) : ISupportApi
{
    public async Task<IReadOnlyList<SlaTargetSummary>> GetSlaTargetsAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        await using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.SlaTargets
            .Where(t => t.TenantId == tenantId)
            .Select(t => new SlaTargetSummary(
                t.CustomerId, t.AppId, t.TargetPercent, t.MeasurementWindowDays))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<OnCallContact>> GetOnCallNowAsync(
        Guid tenantId, DateTime at, CancellationToken ct = default)
    {
        await using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // The roster is the tenant's own: the filter on the schedule's tenant comes first, and
        // nothing below it widens the question.

        List<OnCallContact> shifts = await db.OnCallShifts
            .Where(shift => shift.Schedule.TenantId == tenantId
                         && shift.Schedule.IsEnabled
                         && shift.StartsAt <= at
                         && shift.EndsAt > at
                         && shift.AssigneeEmail != null
                         && shift.AssigneeEmail != "")
            .OrderBy(shift => shift.Schedule.Name)
            .Select(shift => new OnCallContact(shift.AssigneeName, shift.AssigneeEmail!))
            .ToListAsync(ct);

        // One person can be on two schedules, or on both sides of a handover. They get one page.

        return
        [
            .. shifts
                .DistinctBy(contact => contact.Email.Trim().ToLowerInvariant())
                .Select(contact => contact with { Email = contact.Email.Trim() }),
        ];
    }
}
