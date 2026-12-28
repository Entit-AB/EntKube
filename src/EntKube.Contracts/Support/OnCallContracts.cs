using EntKube.Contracts.Telemetry;

namespace EntKube.Contracts.Support;

// The On-Call page, for a caller that has no page.
//
// A schedule is a rota; its shifts say who is on call when, and how to reach them. Switched off,
// a schedule is passed over when the platform asks who is on call, so nobody on it is paged.
// Someone covering who is not our own staff is named from the §18 subconsultant register, and
// refused when the agreement does not yet allow them near the customer's environments. Changes
// answer with IncidentChange, in the same words as the incident and alerting routes.

/// <summary>One of the tenant's on-call schedules, with its shifts, earliest first.</summary>
public sealed record OnCallScheduleView(
    Guid Id,
    string Name,
    string? Description,
    bool IsEnabled,
    DateTime CreatedAt,
    IReadOnlyList<OnCallShiftView> Shifts);

/// <summary>
/// One shift: who is on call, between when and when, and how to reach them.
/// </summary>
/// <param name="Affiliation">Employee, Subconsultant or Partner.</param>
/// <param name="SubconsultantId">The register entry of whoever covers it, when that is not our own staff.</param>
/// <param name="HandoverNotes">What was running hot as the shift ended, written by whoever handed over.</param>
public sealed record OnCallShiftView(
    Guid Id,
    Guid ScheduleId,
    string AssigneeName,
    string? AssigneeEmail,
    string? AssigneePhone,
    string? AssigneeTeamsHandle,
    string Affiliation,
    Guid? SubconsultantId,
    DateTime StartsAt,
    DateTime EndsAt,
    string? Notes,
    string? HandoverNotes);

/// <summary>A schedule as asked for. A new one is switched on.</summary>
public sealed record NewOnCallSchedule(string? Name, string? Description);

/// <summary>A schedule's name, description and whether it is in service, all three as they should be.</summary>
public sealed record OnCallScheduleChange(string? Name, string? Description, bool? IsEnabled);

/// <summary>A shift as asked for, as the page's form sends it.</summary>
/// <param name="Affiliation">Employee when not given; Subconsultant or Partner needs <paramref name="SubconsultantId"/>.</param>
public sealed record NewOnCallShift(
    string? AssigneeName,
    string? AssigneeEmail,
    string? AssigneePhone,
    string? AssigneeTeamsHandle,
    string? Affiliation,
    Guid? SubconsultantId,
    DateTime? StartsAt,
    DateTime? EndsAt,
    string? Notes);

/// <summary>The tenant's on-call schedules and shifts, for a caller that has no page.</summary>
public interface IOnCallOperations
{
    Task<IReadOnlyList<OnCallScheduleView>> ListAsync(Guid tenantId, CancellationToken ct = default);

    Task<OnCallScheduleView?> GetAsync(Guid tenantId, Guid scheduleId, CancellationToken ct = default);

    /// <summary>Whoever is on call right now, across the tenant's switched-on schedules.</summary>
    Task<IReadOnlyList<OnCallShiftView>> NowAsync(Guid tenantId, CancellationToken ct = default);

    Task<IncidentChange<OnCallScheduleView>> CreateScheduleAsync(
        Guid tenantId, NewOnCallSchedule schedule, CancellationToken ct = default);

    /// <summary>Renames a schedule, or switches it off or on. Off, nobody on it is paged.</summary>
    Task<IncidentChange<OnCallScheduleView>> UpdateScheduleAsync(
        Guid tenantId, Guid scheduleId, OnCallScheduleChange change, CancellationToken ct = default);

    /// <summary>Deletes a schedule and every shift on it.</summary>
    Task<IncidentChange> DeleteScheduleAsync(Guid tenantId, Guid scheduleId, CancellationToken ct = default);

    Task<IncidentChange<OnCallShiftView>> AddShiftAsync(
        Guid tenantId, Guid scheduleId, NewOnCallShift shift, CancellationToken ct = default);

    Task<IncidentChange> DeleteShiftAsync(Guid tenantId, Guid shiftId, CancellationToken ct = default);

    /// <summary>Writes, or with nothing given clears, a shift's handover note.</summary>
    Task<IncidentChange<OnCallShiftView>> RecordHandoverAsync(
        Guid tenantId, Guid shiftId, string? notes, CancellationToken ct = default);
}
