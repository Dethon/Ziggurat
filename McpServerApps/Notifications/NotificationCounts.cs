using System.Collections.Concurrent;
using Domain.DTOs.Channel;
using McpServerApps.Store;

namespace McpServerApps.Notifications;

// How many notifications each person had from each app over the last 24 hours (RollingDay), from its page
// and whatever else of it notifies. Kept beside the repository (BuiltAppStore.NotifiedFile), apart from
// who turned them on: a restart, or turning notifications off and on, lifts no limit. Each app's file is read
// and rewritten one at a time, so two together never both take the last one.
public sealed class NotificationCounts(BuiltAppStore store, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);

    private sealed record Minute(DateTimeOffset Start, int Count);

    private sealed record Told(string TenantId, string UserId, IReadOnlyList<Minute> Minutes);

    public async Task<NotificationCount> TryCountAsync(BuiltApp app, Account person, int limit, CancellationToken ct)
    {
        var gate = _apps.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (await ReadAsync(app, now, ct) is not { } everyone)
            {
                return new NotificationCount.Gone();
            }

            bool theirs(Told told) => told.TenantId == person.TenantId && told.UserId == person.UserId;
            var minutes = everyone.FirstOrDefault(theirs)?.Minutes ?? [];
            if (minutes.Sum(minute => minute.Count) >= limit)
            {
                return new NotificationCount.Capped(limit, RollingDay.FreesAt(minutes.Select(m => (m.Start, m.Count)), limit));
            }

            var start = RollingDay.MinuteOf(now);
            var count = minutes.FirstOrDefault(minute => minute.Start == start)?.Count ?? 0;
            var counted = new Told(person.TenantId, person.UserId,
                [.. minutes.Where(minute => minute.Start != start), new Minute(start, count + 1)]);
            return await KeptList.WriteAsync<Told>(store.NotifiedFile(app), [.. everyone.Where(told => !theirs(told)), counted], ct)
                ? new NotificationCount.Counted()
                : new NotificationCount.Gone();
        }
        finally
        {
            gate.Release();
        }
    }

    // Whoever still has any counting, or null when the app is gone.
    private async Task<IReadOnlyList<Told>?> ReadAsync(BuiltApp app, DateTimeOffset now, CancellationToken ct) =>
        await KeptList.ReadAsync<Told>(store.NotifiedFile(app), ct) is { } everyone
            ?
            [
                .. everyone
                    .Select(told => told with { Minutes = [.. told.Minutes.Where(minute => RollingDay.StillCounts(minute.Start, now))] })
                    .Where(told => told.Minutes.Count > 0)
            ]
            : null;
}

public abstract record NotificationCount
{
    public sealed record Counted : NotificationCount;

    // FreesAt: when one is counted again, null for never.
    public sealed record Capped(int Limit, DateTimeOffset? FreesAt) : NotificationCount;

    // The app was deleted meanwhile.
    public sealed record Gone : NotificationCount;
}