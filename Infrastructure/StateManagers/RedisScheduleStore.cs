using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// Every key names the household: `schedule@{tenantId}:{id}` and the household's set
// `schedules@{tenantId}`. The '@' keeps the shape apart from the one before households
// (`schedule:{id}`, `schedules`), so the household migration's pattern for what is still unmoved can
// never match a household's schedule. What is due is one set for the deployment's one dispatcher,
// its members `{tenantId}:{id}` — a household id is hex, so the first ':' ends it.
//
// A one-shot's horizon is counted on the store's clock — the server's TimeProvider, which a stack with
// a pinned clock replaces — never the wall's, so a one-shot due on the pinned day is still there to read.
public sealed class RedisScheduleStore(IConnectionMultiplexer redis, TimeProvider? clock = null) : IScheduleStore
{
    public const string DueSetKey = "schedules-due";
    private static readonly TimeSpan _oneShotBuffer = TimeSpan.FromHours(1);

    // While a due schedule is handed over and its outcome written: far longer than that takes, and how long the server
    // dying in between leaves it unwritable and unfired.
    private static readonly TimeSpan _firingFor = TimeSpan.FromSeconds(30);

    private readonly IDatabase _db = redis.GetDatabase();

    public static string ScheduleKey(string tenantId, string id) => ScheduleKeys.Schedule(tenantId, id);

    public static string HouseholdSetKey(string tenantId) => ScheduleKeys.Household(tenantId);

    public static string DueMember(string tenantId, string id) => $"{tenantId}:{id}";

    private static string FiringKey(string tenantId, string id) => $"schedule-firing@{tenantId}:{id}";

    public async Task<bool> CreateAsync(Schedule schedule, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(schedule.TenantId, nameof(schedule.TenantId));
        var creation = _db.CreateTransaction();
        creation.AddCondition(Condition.KeyNotExists(ScheduleKey(schedule.TenantId, schedule.Id)));
        Write(creation, schedule);
        return await creation.ExecuteAsync();
    }

    public async Task<ScheduleReplaced> ReplaceAsync(Schedule was, Schedule now, CancellationToken ct = default)
    {
        if (was.TenantId != now.TenantId)
        {
            throw new ArgumentException("A schedule stays its household's.", nameof(now));
        }

        if (await KeptAsReadAsync(was) is not { } kept)
        {
            return ScheduleReplaced.Changed;
        }

        var replacement = _db.CreateTransaction();
        replacement.AddCondition(Condition.StringEqual(ScheduleKey(was.TenantId, was.Id), kept));
        replacement.AddCondition(Condition.KeyNotExists(FiringKey(was.TenantId, was.Id)));
        ConditionResult? free = null;
        if (now.Id != was.Id)
        {
            free = replacement.AddCondition(Condition.KeyNotExists(ScheduleKey(now.TenantId, now.Id)));
            Remove(replacement, was.TenantId, was.Id);
        }

        Write(replacement, now);
        return await replacement.ExecuteAsync()
            ? ScheduleReplaced.Replaced
            : free is { WasSatisfied: false }
                ? ScheduleReplaced.Taken
                : ScheduleReplaced.Changed;
    }

    // The stored text of a schedule, where it still says what was read; null where it says anything else or is gone. An
    // older record spells the same schedule with fewer fields, so the two are compared as this store writes them.
    private async Task<RedisValue?> KeptAsReadAsync(Schedule read)
    {
        var kept = await _db.StringGetAsync(ScheduleKey(read.TenantId, read.Id));
        return !kept.IsNullOrEmpty
               && JsonSerializer.Serialize(JsonSerializer.Deserialize<Schedule>(kept.ToString())) == JsonSerializer.Serialize(read)
            ? kept
            : default(RedisValue?);
    }

    private void Write(ITransaction transaction, Schedule schedule)
    {
        var key = ScheduleKey(schedule.TenantId, schedule.Id);
        var member = DueMember(schedule.TenantId, schedule.Id);
        _ = transaction.StringSetAsync(key, JsonSerializer.Serialize(schedule));
        _ = transaction.SetAddAsync(HouseholdSetKey(schedule.TenantId), schedule.Id);
        _ = schedule.NextRunAt is { } next
            ? transaction.SortedSetAddAsync(DueSetKey, member, next.Ticks)
            : transaction.SortedSetRemoveAsync(DueSetKey, member);

        if (schedule.CronExpression is null && schedule.RunAt is { } runAt)
        {
            _ = transaction.KeyExpireAsync(key, runAt.Add(_oneShotBuffer) - (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        }
    }

    private static void Remove(ITransaction transaction, string tenantId, string id)
    {
        _ = transaction.KeyDeleteAsync([ScheduleKey(tenantId, id), FiringKey(tenantId, id)]);
        _ = transaction.SetRemoveAsync(HouseholdSetKey(tenantId), id);
        _ = transaction.SortedSetRemoveAsync(DueSetKey, DueMember(tenantId, id));
    }

    public async Task<Schedule?> GetAsync(string tenantId, string id, CancellationToken ct = default)
    {
        var json = await _db.StringGetAsync(ScheduleKey(tenantId, id));
        return json.IsNullOrEmpty ? null : JsonSerializer.Deserialize<Schedule>(json.ToString());
    }

    public async Task<IReadOnlyList<Schedule>> ListAsync(string tenantId, CancellationToken ct = default)
    {
        var ids = await _db.SetMembersAsync(HouseholdSetKey(tenantId));
        var schedules = await Task.WhenAll(ids.Select(id => GetAsync(tenantId, id.ToString(), ct)));
        return schedules.OfType<Schedule>().OrderBy(s => s.NextRunAt ?? DateTime.MaxValue).ToList();
    }

    // A scan, which is fine for the operator's occasional housekeeping and nothing else.
    public async Task<IReadOnlyList<Schedule>> ListEveryHouseholdAsync(CancellationToken ct = default)
    {
        var households = new List<string>();
        foreach (var endpoint in redis.GetEndPoints())
        {
            await foreach (var key in redis.GetServer(endpoint)
                               .KeysAsync(_db.Database, $"{ScheduleKeys.HouseholdPrefix}*").WithCancellation(ct))
            {
                households.Add(key.ToString()[ScheduleKeys.HouseholdPrefix.Length..]);
            }
        }

        var lists = await Task.WhenAll(households.Distinct().Select(h => ListAsync(h, ct)));
        return [.. lists.SelectMany(l => l)];
    }

    public async Task DeleteAsync(string tenantId, string id, CancellationToken ct = default)
    {
        var removal = _db.CreateTransaction();
        Remove(removal, tenantId, id);
        await removal.ExecuteAsync();
    }

    public async Task<IReadOnlyList<Schedule>> GetDueSchedulesAsync(DateTime asOf, CancellationToken ct = default)
    {
        var due = await _db.SortedSetRangeByScoreAsync(
            DueSetKey,
            stop: asOf.Ticks,
            take: 100);

        var schedules = await Task.WhenAll(due
            .Select(member => member.ToString())
            .Where(member => member.Contains(':'))
            .Select(member => (TenantId: member[..member.IndexOf(':')], Id: member[(member.IndexOf(':') + 1)..]))
            .Select(async named => (Named: named, Kept: await GetAsync(named.TenantId, named.Id, ct))));

        // A one-shot nobody took expires by itself and stays named here, ahead of everything due after it: a hundred
        // of them would be all this ever answered. What waited behind them is the next tick's.
        await Task.WhenAll(schedules
            .Where(schedule => schedule.Kept is null)
            .Select(schedule => ForgetExpiredAsync(schedule.Named.TenantId, schedule.Named.Id)));
        return [.. schedules.Select(schedule => schedule.Kept).OfType<Schedule>()];
    }

    // Unless one was written under the id since.
    private Task ForgetExpiredAsync(string tenantId, string id)
    {
        var removal = _db.CreateTransaction();
        removal.AddCondition(Condition.KeyNotExists(ScheduleKey(tenantId, id)));
        Remove(removal, tenantId, id);
        return removal.ExecuteAsync();
    }

    public async Task<bool> TryBeginFireAsync(Schedule due, CancellationToken ct = default)
    {
        if (await KeptAsReadAsync(due) is not { } kept)
        {
            return false;
        }

        var hold = _db.CreateTransaction();
        hold.AddCondition(Condition.StringEqual(ScheduleKey(due.TenantId, due.Id), kept));
        hold.AddCondition(Condition.KeyNotExists(FiringKey(due.TenantId, due.Id)));
        _ = hold.StringSetAsync(FiringKey(due.TenantId, due.Id), 1, _firingFor);
        return await hold.ExecuteAsync();
    }

    public Task EndFireAsync(string tenantId, string id, CancellationToken ct = default) =>
        _db.KeyDeleteAsync(FiringKey(tenantId, id));

    public async Task UpdateLastRunAsync(string tenantId, string id, DateTime lastRunAt, DateTime? nextRunAt,
        CancellationToken ct = default)
    {
        // Only what is there is written to, or a delete landing between the read and the write would be undone.
        var key = ScheduleKey(tenantId, id);
        while (await _db.StringGetAsync(key) is { IsNullOrEmpty: false } kept)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = _db.CreateTransaction();
            outcome.AddCondition(Condition.StringEqual(key, kept));
            Write(outcome, JsonSerializer.Deserialize<Schedule>(kept.ToString())! with { LastRunAt = lastRunAt, NextRunAt = nextRunAt });
            _ = outcome.KeyDeleteAsync(FiringKey(tenantId, id));
            if (await outcome.ExecuteAsync())
            {
                return;
            }
        }
    }
}