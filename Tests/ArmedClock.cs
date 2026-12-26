using Microsoft.Extensions.Time.Testing;

namespace Tests;

// Advancing a fake clock is a claim about ordering: the code under test must already have asked for
// the timer the advance is meant to fire. Nothing in FakeTimeProvider enforces that. An advance past
// a timer that does not exist yet fires nothing, the code arms it a moment later against a clock
// that has already moved, and the test then waits for an effect that can no longer arrive — so the
// failure surfaces as a timeout that never fired rather than as the ordering that did not hold.
//
// Tests bridged that gap by sleeping first, which makes the ordering likely instead of certain, and
// the suite running at full width is where likely runs out. A timer announces itself when it is
// created, so waiting for one is an observation of the precondition rather than a guess at it.
//
// Timers carry their due time because a loop usually has more than one outstanding — a reply
// backstop and a playback tail overlap — and advancing on "some timer appeared" would fire whichever
// came first. Both `Task.Delay(span, clock, ct)` and `task.WaitAsync(span, clock, ct)` arm exactly
// one timer whose due time is that span, so the span the production code passes is the handle the
// test already holds. A zero-length delay completes without arming anything, so a wait of no length
// is not one of these and needs no advance.
public sealed class ArmedClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly Lock _gate = new();

    // Two questions a test asks. `_armed` is monotonic and answers "has this ever been armed", which suits a
    // wait that happens once. `_outstanding` holds the timers neither fired (once, for a one-shot) nor let go,
    // which is what a wait that recurs needs: Task.Delay and Task.WaitAsync each let their timer go when they
    // end, so a second identical wait later in the same test is distinguishable from the first one having fired.
    private readonly List<TimeSpan> _armed = [];
    private readonly HashSet<Tracked> _outstanding = [];

    // Callbacks under way on any thread: an advance is over once what it set off has run, not once it began.
    private int _running;

    // Set on a thread while it runs a timer's callback, so an advance made from inside one does not wait for
    // what only that thread, once back out of the callback, fires.
    [ThreadStatic] private static int _inCallback;

    // Who armed each wait still outstanding, kept only where a test asks: a stack apiece would cost every
    // timer of the suite.
    public bool KeepsCreators { get; init; }

    public ArmedClock() : this(DateTimeOffset.UtcNow)
    {
    }

    public override ITimer CreateTimer(
        TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var tracked = new Tracked(this, dueTime, period, KeepsCreators ? Environment.StackTrace : null);
        // Registered with the provider first and counted after: a test that sees the count advances
        // at once, and an advance between the two moved time under a timer the provider did not hold
        // yet, which was then due a whole span later and never fired.
        tracked.Inner = base.CreateTimer(tracked.Wrap(callback), state, dueTime, period);
        tracked.Armed(dueTime, period, firedBefore: 0);
        lock (_gate)
        {
            _armed.Add(dueTime);
            if (!tracked.IsSpent)
            {
                _outstanding.Add(tracked);
            }
        }

        return tracked;
    }

    // FakeTimeProvider wakes due timers on one thread at a time, and reading the clock or arming a timer takes
    // that turn as an advance does: an advance made while the code under test is doing either returns at once,
    // leaving what it made due to fire on that thread a moment later. Every advance here means "and what that
    // made due has fired", so it waits for it: else a test saw the wait it had just ended still outstanding,
    // took it for the next one, and read what that wait guarded before it had happened.
    public new void Advance(TimeSpan delta)
    {
        base.Advance(delta);
        if (_inCallback > 0)
        {
            return;
        }

        var now = base.GetUtcNow();
        if (!SpinWait.SpinUntil(() => !DueAt(now), TimeSpan.FromSeconds(30)))
        {
            throw new TimeoutException("A timer an advance made due never fired, or its callback never returned");
        }
    }

    private bool DueAt(DateTimeOffset now)
    {
        lock (_gate)
        {
            return _running > 0 || _outstanding.Any(timer => timer.WakeAt <= now);
        }
    }

    // Waits for the code under test to arm the wait this advance is meant to end, then ends it.
    // `previously` carries the count already armed for that due time when the same wait recurs, so
    // the first one's timer cannot answer for the second.
    public async Task AdvancePastAsync(TimeSpan due, int previously = 0)
    {
        await WaitUntilArmedAsync(due, previously);
        Advance(due);
    }

    // The other half of the same problem: a test that parks a wait and then does something it
    // expects the parked wait to see. Arming the timeout is the last step of parking, so a timer
    // with that due time is the signal that the code is ready to be interfered with.
    public Task WaitUntilArmedAsync(TimeSpan due, int previously = 0) =>
        Eventually.Until(
            () => ArmedFor(due) > previously, $"the code to arm a {due.TotalMilliseconds:0}ms wait");

    // The same question asked as "one is outstanding right now", for a wait a test settles more than
    // once. It needs no baseline and cannot be answered by a timer that has already fired.
    //
    // There is deliberately no "wait for any timer" here. It reads as the convenient answer when the
    // code picks the span rather than the test — a playback tail is as long as its audio — and it is
    // wrong for exactly the tests that want it: a voice turn still holds its capture's gate timers
    // on the same clock, so "some wait is outstanding" was answered instantly by one of those, the
    // advance landed before the loop had parked, and the turn then waited out a clock already past
    // it. A span the test cannot name is one it should work out, not one to match loosely.
    public Task WaitForLiveAsync(TimeSpan due) =>
        Eventually.Until(
            () => Live(due), $"a {due.TotalMilliseconds:0}ms wait to be outstanding");

    public async Task AdvancePastLiveAsync(TimeSpan due, TimeSpan by)
    {
        await WaitForLiveAsync(due);
        Advance(by);
    }

    // How many waits of that length were ever armed: the baseline `previously` takes.
    public int ArmedFor(TimeSpan due)
    {
        lock (_gate)
        {
            return _armed.Count(t => t == due);
        }
    }

    // Whether a wait of that length is outstanding now: what shows that one ended was let go.
    public bool IsLive(TimeSpan due) => Live(due);

    // The stacks that armed the waits of that length outstanding now (KeepsCreators).
    public IReadOnlyList<string> LiveCreators(TimeSpan due)
    {
        lock (_gate)
        {
            return [.. _outstanding.Where(timer => timer.Due == due).Select(timer => timer.By ?? "")];
        }
    }

    private bool Live(TimeSpan due)
    {
        lock (_gate)
        {
            return _outstanding.Any(timer => timer.Due == due);
        }
    }

    private sealed class Tracked(ArmedClock clock, TimeSpan due, TimeSpan period, string? by) : ITimer
    {
        private int _disposed;
        private int _fired;
        private TimeSpan _period = period;

        public ITimer Inner { get; set; } = null!;

        public TimeSpan Due => due;

        public string? By => by;

        // When it fires next, as far as this clock knows; MaxValue once it never will.
        public DateTimeOffset WakeAt { get; private set; } = DateTimeOffset.MaxValue;

        public bool IsSpent => WakeAt == DateTimeOffset.MaxValue;

        public TimerCallback Wrap(TimerCallback callback) => state =>
        {
            // Read on the thread waking timers, which no other wakes while it does, so this is the provider's time.
            var began = clock.GetUtcNow();
            lock (clock._gate)
            {
                _fired++;
                clock._running++;
                // A one-shot that has fired waits for nothing more, whether or not its owner has let it go yet.
                if (!Periodic(_period))
                {
                    WakeAt = DateTimeOffset.MaxValue;
                    clock._outstanding.Remove(this);
                }
            }

            _inCallback++;
            try
            {
                callback(state);
            }
            finally
            {
                _inCallback--;
                var ended = clock.GetUtcNow();
                lock (clock._gate)
                {
                    // As the provider reschedules one: a period on from when it was due, or from now where time
                    // moved during the callback.
                    if (Periodic(_period) && !IsSpent)
                    {
                        WakeAt = (ended == began ? WakeAt : ended) + _period;
                    }

                    clock._running--;
                }
            }
        };

        // Read after the provider holds it, so a concurrent advance can only make this later than the
        // provider's own time, never earlier: an advance waiting on it then never waits for one not yet due.
        // A one-shot that fired meanwhile (a zero wait does at once) is spent.
        public void Armed(TimeSpan dueTime, TimeSpan newPeriod, int firedBefore)
        {
            var now = clock.GetUtcNow();
            lock (clock._gate)
            {
                _period = newPeriod;
                WakeAt = dueTime == Timeout.InfiniteTimeSpan || Volatile.Read(ref _disposed) != 0
                         || (!Periodic(newPeriod) && _fired > firedBefore)
                    ? DateTimeOffset.MaxValue
                    : now + dueTime;
            }
        }

        public int Fired
        {
            get
            {
                lock (clock._gate)
                {
                    return _fired;
                }
            }
        }

        private static bool Periodic(TimeSpan period) => period != Timeout.InfiniteTimeSpan && period > TimeSpan.Zero;

        public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
        {
            var firedBefore = Fired;
            var changed = Inner.Change(dueTime, newPeriod);
            Armed(dueTime, newPeriod, firedBefore);
            lock (clock._gate)
            {
                if (!IsSpent && Volatile.Read(ref _disposed) == 0)
                {
                    clock._outstanding.Add(this);
                }
            }

            return changed;
        }

        public void Dispose()
        {
            Retire();
            Inner.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            Retire();
            await Inner.DisposeAsync();
        }

        private void Retire()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (clock._gate)
            {
                WakeAt = DateTimeOffset.MaxValue;
                clock._outstanding.Remove(this);
            }
        }
    }
}