using Microsoft.Extensions.Time.Testing;

namespace Tests.Integration.Fixtures;

// A fake clock whose wall time can be set back or forward apart from its passing time, as a machine's is
// when it is resynced: FakeTimeProvider refuses to go back, and keeps the two as one. It starts at the
// machine's now, since a check's session, on the machine's clock, ends at the check's deadline.
internal sealed class SteppedWallClock : TimeProvider
{
    private readonly FakeTimeProvider _passing = new(DateTimeOffset.UtcNow);
    private long _steppedTicks;

    public override DateTimeOffset GetUtcNow() => _passing.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _steppedTicks));

    public override long GetTimestamp() => _passing.GetTimestamp();

    public override long TimestampFrequency => _passing.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => _passing.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        _passing.CreateTimer(callback, state, dueTime, period);

    public void Advance(TimeSpan by) => _passing.Advance(by);

    public void StepWall(TimeSpan by) => Interlocked.Add(ref _steppedTicks, by.Ticks);
}