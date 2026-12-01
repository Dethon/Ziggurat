namespace McpServerApps.Store;

// How something is counted over the last 24 hours (an app's asks, its notifications to one person): by the
// minute it happened in. A minute stops counting a day after it began, so a thing counts for a day less at
// most a minute, and what is kept is at most a day's minutes however many there were.
public static class RollingDay
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(1);

    public static DateTimeOffset MinuteOf(DateTimeOffset now) =>
        new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);

    public static bool StillCounts(DateTimeOffset minute, DateTimeOffset now) => now - minute < Window;

    // When the oldest minutes have rolled out far enough to bring the count under the limit; never, for a
    // limit of none. Asked of a count that has reached it.
    public static DateTimeOffset? FreesAt(IEnumerable<(DateTimeOffset Minute, int Count)> counted, int limit)
    {
        if (limit <= 0)
        {
            return null;
        }

        var ordered = counted.OrderBy(minute => minute.Minute).ToList();
        var total = ordered.Sum(minute => minute.Count);
        return ordered
            .Where((_, i) => total - ordered.Take(i + 1).Sum(minute => minute.Count) < limit)
            .Select(minute => minute.Minute + Window)
            .First();
    }
}