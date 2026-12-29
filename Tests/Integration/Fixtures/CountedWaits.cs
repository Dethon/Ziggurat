using System.Collections.Concurrent;

namespace Tests.Integration.Fixtures;

// The system's own time, that says which waits were begun on it: a test that must know a wait is under way, or how
// often it was waited, asks here and times nothing.
internal sealed class CountedWaits : TimeProvider
{
    private readonly ConcurrentQueue<TimeSpan> _spans = new();

    public int Of(TimeSpan span) => _spans.Count(one => one == span);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _spans.Enqueue(dueTime);
        return base.CreateTimer(callback, state, dueTime, period);
    }
}