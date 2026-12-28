namespace McpChannelSignalR.Services;

// When a topic begins, which is its place in every list until somebody moves it (TopicPlace). Always later than
// the one before: a machine's clock is set back now and then, and a topic begun just after would stand under
// the one begun just before for good.
public sealed class TopicBeginnings(TimeProvider time)
{
    private readonly Lock _lock = new();
    private long _last;

    public DateTimeOffset Next()
    {
        lock (_lock)
        {
            _last = Math.Max(_last + 1, time.GetUtcNow().UtcTicks);
            return new DateTimeOffset(_last, TimeSpan.Zero);
        }
    }
}