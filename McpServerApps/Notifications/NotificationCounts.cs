using System.Collections.Concurrent;
using System.Text.Json;
using Domain.DTOs.Channel;
using McpServerApps.Store;

namespace McpServerApps.Notifications;

// How many notifications each person had from each app over the last 24 hours (RollingDay), from its page
// and whatever else of it notifies. Kept beside the repository (BuiltAppStore.NotifiedFile), apart from
// their devices: a restart, or turning notifications off and on, lifts no limit. Each app's file is read
// and rewritten one at a time, so two together never both take the last one.
public sealed class NotificationCounts(BuiltAppStore store, TimeProvider clock)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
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
            return await WriteAsync(app, [.. everyone.Where(told => !theirs(told)), counted], ct)
                ? new NotificationCount.Counted()
                : new NotificationCount.Gone();
        }
        finally
        {
            gate.Release();
        }
    }

    // Whoever still has any counting, or null when the app is gone.
    private async Task<IReadOnlyList<Told>?> ReadAsync(BuiltApp app, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(store.NotifiedFile(app));
            var everyone = await JsonSerializer.DeserializeAsync<List<Told>>(stream, _json, ct) ?? [];
            return
            [
                .. everyone
                    .Select(told => told with { Minutes = [.. told.Minutes.Where(minute => RollingDay.StillCounts(minute.Start, now))] })
                    .Where(told => told.Minutes.Count > 0)
            ];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    // False when the app was deleted meanwhile: its directory is never made again.
    private async Task<bool> WriteAsync(BuiltApp app, IReadOnlyList<Told> everyone, CancellationToken ct)
    {
        var file = store.NotifiedFile(app);
        var temp = file + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(everyone, _json), ct);
            File.Move(temp, file, overwrite: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}

public abstract record NotificationCount
{
    public sealed record Counted : NotificationCount;

    // FreesAt: when one is counted again, null for never.
    public sealed record Capped(int Limit, DateTimeOffset? FreesAt) : NotificationCount;

    // The app was deleted meanwhile.
    public sealed record Gone : NotificationCount;
}