using Domain.Contracts;
using Domain.DTOs;

namespace Tests.Unit.Domain.Scheduling.Vfs;

// Keyed as the real store keys them, by household and id, so a view of one household sees nothing
// of another's. Items holds every household's by id, for the tests that seed one household.
public sealed class FakeScheduleStore : IScheduleStore
{
    private readonly Dictionary<(string TenantId, string Id), Schedule> _byHousehold = new();

    public IReadOnlyDictionary<string, Schedule> Items =>
        _byHousehold.Values.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());

    public Task<bool> CreateAsync(Schedule schedule, CancellationToken ct = default) =>
        Task.FromResult(_byHousehold.TryAdd((schedule.TenantId, schedule.Id), schedule));

    // One caller at a time here: what a write lands between is ScheduleWritesAndFiresTests', on the real store.
    public Task<ScheduleReplaced> ReplaceAsync(Schedule was, Schedule now, CancellationToken ct = default)
    {
        if (_byHousehold.GetValueOrDefault((was.TenantId, was.Id)) != was)
        {
            return Task.FromResult(ScheduleReplaced.Changed);
        }

        if (now.Id != was.Id && _byHousehold.ContainsKey((now.TenantId, now.Id)))
        {
            return Task.FromResult(ScheduleReplaced.Taken);
        }

        _byHousehold.Remove((was.TenantId, was.Id));
        _byHousehold[(now.TenantId, now.Id)] = now;
        return Task.FromResult(ScheduleReplaced.Replaced);
    }

    public Task<bool> TryBeginFireAsync(Schedule due, CancellationToken ct = default) =>
        Task.FromResult(_byHousehold.GetValueOrDefault((due.TenantId, due.Id)) == due);

    public Task EndFireAsync(string tenantId, string id, CancellationToken ct = default) => Task.CompletedTask;

    public Task<Schedule?> GetAsync(string tenantId, string id, CancellationToken ct = default)
        => Task.FromResult(_byHousehold.GetValueOrDefault((tenantId, id)));

    public Task<IReadOnlyList<Schedule>> ListAsync(string tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Schedule>>(_byHousehold.Values.Where(s => s.TenantId == tenantId).ToList());

    public Task<IReadOnlyList<Schedule>> ListEveryHouseholdAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Schedule>>(_byHousehold.Values.ToList());

    public Task DeleteAsync(string tenantId, string id, CancellationToken ct = default)
    {
        _byHousehold.Remove((tenantId, id));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Schedule>> GetDueSchedulesAsync(DateTime asOf, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Schedule>>(_byHousehold.Values.Where(s => s.NextRunAt <= asOf).ToList());

    public Task UpdateLastRunAsync(string tenantId, string id, DateTime lastRunAt, DateTime? nextRunAt,
        CancellationToken ct = default)
    {
        if (_byHousehold.TryGetValue((tenantId, id), out var s))
        {
            _byHousehold[(tenantId, id)] = s with { LastRunAt = lastRunAt, NextRunAt = nextRunAt };
        }

        return Task.CompletedTask;
    }
}