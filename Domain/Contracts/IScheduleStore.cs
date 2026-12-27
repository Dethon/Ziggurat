using Domain.DTOs;

namespace Domain.Contracts;

// A household's schedules, kept under its id: every read but the dispatcher's names the household,
// so the store can never answer one household with another's schedule, even under the same id.
//
// Two parties write one: the mount, for whoever edits or renames it, and the dispatcher that fires it. Neither ever
// writes over what it has not read (ReplaceAsync, TryBeginFireAsync), so a schedule is never lost between two writes,
// and a time that fired is due again under no id.
public interface IScheduleStore
{
    // Kept under the schedule's own TenantId, which must name a household. False, and nothing written, where the
    // household has one by that id.
    Task<bool> CreateAsync(Schedule schedule, CancellationToken ct = default);
    Task<Schedule?> GetAsync(string tenantId, string id, CancellationToken ct = default);
    Task<IReadOnlyList<Schedule>> ListAsync(string tenantId, CancellationToken ct = default);

    // Every household's, for the operator's housekeeping (redelegate) alone: no turn reads this.
    Task<IReadOnlyList<Schedule>> ListEveryHouseholdAsync(CancellationToken ct = default);

    // Writes `now` in the place of `was`, under the id it names, whole or not at all: only while the schedule is still
    // as `was` was read and nothing is firing it.
    Task<ScheduleReplaced> ReplaceAsync(Schedule was, Schedule now, CancellationToken ct = default);
    Task DeleteAsync(string tenantId, string id, CancellationToken ct = default);

    // The deployment's one dispatcher fires every household's, each schedule saying whose it is.
    Task<IReadOnlyList<Schedule>> GetDueSchedulesAsync(DateTime asOf, CancellationToken ct = default);

    // Holds a due schedule for its fire: until the fire is settled (UpdateLastRunAsync, DeleteAsync) or called off
    // (EndFireAsync), no write replaces it. False, and nothing held, where it is no longer as it was read as due. A
    // hold nobody ended runs out by itself.
    Task<bool> TryBeginFireAsync(Schedule due, CancellationToken ct = default);
    Task EndFireAsync(string tenantId, string id, CancellationToken ct = default);

    // A fire's outcome, on the schedule it was held for; nothing where it was deleted meanwhile.
    Task UpdateLastRunAsync(string tenantId, string id, DateTime lastRunAt, DateTime? nextRunAt, CancellationToken ct = default);
}

public enum ScheduleReplaced
{
    Replaced,

    // Written to, fired or deleted since it was read, or being fired now: read it again.
    Changed,

    // Another schedule of the household has the id.
    Taken
}