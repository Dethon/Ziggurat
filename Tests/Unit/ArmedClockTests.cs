using Shouldly;

namespace Tests.Unit;

public class ArmedClockTests
{
    // A timer the clock reports armed is one an advance fires. The clock used to count a timer
    // before the fake provider held it, so an advance landing between the two moved time under a
    // timer not yet registered, which was then due a whole span after the advance and never fired —
    // a wait that timed out at a minute in the full suite, once in many runs.
    [Fact]
    public async Task ATimerReportedArmed_IsFiredByTheAdvance()
    {
        var stuck = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 20_000),
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount * 4 },
            async (_, _) =>
            {
                var clock = new ArmedClock();
                var delay = Task.Run(() => Task.Delay(TimeSpan.FromSeconds(1), clock));

                await clock.AdvancePastAsync(TimeSpan.FromSeconds(1));

                if (await Task.WhenAny(delay, Task.Delay(TimeSpan.FromSeconds(2))) != delay)
                {
                    Interlocked.Increment(ref stuck);
                }
            });

        stuck.ShouldBe(0);
    }

    // FakeTimeProvider wakes timers on one thread at a time, and reading the clock takes that turn too, so an
    // advance made meanwhile returned having fired nothing: the wait it ended still looked outstanding, and the
    // background tests took it for the poller parked again and read a run before it had been made.
    [Fact]
    public async Task AnAdvanceMadeWhileAnotherThreadIsWakingTimers_ReturnsOnceWhatItMadeDueHasFired()
    {
        var clock = new ArmedClock();
        using var holding = new ManualResetEventSlim();
        using var held = new ManualResetEventSlim();
        using var blocker = clock.CreateTimer(_ =>
        {
            held.Set();
            holding.Wait();
        }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        var waking = Task.Run(() => clock.Advance(TimeSpan.FromSeconds(1)));
        held.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        var fired = 0;
        using var ours = clock.CreateTimer(_ => Interlocked.Increment(ref fired), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        _ = Task.Delay(200).ContinueWith(_ => holding.Set());

        clock.Advance(TimeSpan.FromSeconds(1));

        Volatile.Read(ref fired).ShouldBe(1);
        clock.IsLive(TimeSpan.FromSeconds(1)).ShouldBeFalse();
        await waking;
    }

    // The provider reschedules a periodic timer from where time is once its callback returns, if time moved during
    // it; an advance that reckoned a period on from when it was due waited for a firing the provider never makes.
    [Fact]
    public void APeriodicTimerWhoseCallbackMovedTime_IsDueAPeriodOnFromThen()
    {
        var clock = new ArmedClock();
        var fired = 0;
        using var ticking = clock.CreateTimer(_ =>
        {
            if (Interlocked.Increment(ref fired) == 1)
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
            }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));

        Should.CompleteIn(() => clock.Advance(TimeSpan.FromMilliseconds(500)), TimeSpan.FromSeconds(5));
        Volatile.Read(ref fired).ShouldBe(1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Volatile.Read(ref fired).ShouldBe(2);
    }
}