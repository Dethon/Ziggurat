using Shouldly;

namespace Tests.Unit;

public class ReaperStartTests
{
    [Fact]
    public async Task AStartThatFails_RemovesWhatItLeftUnderItsNameBeforeTryingAgain()
    {
        var calls = new List<string>();
        var starts = 0;

        var started = await ReaperStart.RunAsync(
            _ => ++starts == 1 ? throw new InvalidOperationException("Could not find resource 'DockerContainer'") : Task.CompletedTask,
            _ =>
            {
                calls.Add($"remove after start {starts}");
                return Task.CompletedTask;
            },
            attempts: 3,
            CancellationToken.None);

        started.ShouldBeTrue();
        starts.ShouldBe(2);
        calls.ShouldBe(["remove after start 1"]);
    }

    // A start Docker never answers held the whole run's budget: every collection waited a minute before
    // its first test. An attempt has a span of its own, after which what it left is removed and the next
    // is made.
    [Fact]
    public async Task AStartThatHangs_IsGivenUpOnAfterItsOwnSpan_AndTriedAgain()
    {
        var calls = new List<string>();
        var starts = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var started = await ReaperStart.RunAsync(
            ct => ++starts == 1 ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask,
            _ =>
            {
                calls.Add($"remove after start {starts}");
                return Task.CompletedTask;
            },
            attempts: 3,
            CancellationToken.None,
            attemptSpan: TimeSpan.FromMilliseconds(200));

        started.ShouldBeTrue();
        starts.ShouldBe(2);
        calls.ShouldBe(["remove after start 1"]);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    // Twenty seconds of a run once went to a start that hung, and nothing said so: the run passed late.
    [Fact]
    public async Task AnAttemptGivenUpOn_IsSaid_WithWhatEndedIt()
    {
        var said = new List<string>();

        await ReaperStart.RunAsync(
            start: _ => said.Count == 0 ? throw new InvalidOperationException("no such container") : Task.CompletedTask,
            removeLeftover: _ => Task.CompletedTask,
            attempts: 3,
            CancellationToken.None,
            said: said.Add);

        said.Count.ShouldBe(1);
        said[0].ShouldContain("attempt 1");
        said[0].ShouldContain("no such container");
    }

    // The clock Docker stamps by steps back a second or so twice a minute here. A reaper made just before a
    // step says "Started" at a time before its own creation, and Testcontainers, which reads a container's
    // lines from its creation on, waits for that line until it is stopped: one start in twenty-five, five
    // seconds each. A start seen to be lost is left at once.
    [Fact]
    public async Task AStartSeenToBeLost_IsGivenUpAtOnce_AndSaidWithWhy()
    {
        var said = new List<string>();
        var starts = 0;
        var began = System.Diagnostics.Stopwatch.GetTimestamp();

        var started = await ReaperStart.RunAsync(
            start: ct => ++starts == 1 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask,
            removeLeftover: _ => Task.CompletedTask,
            attempts: 3,
            CancellationToken.None,
            attemptSpan: TimeSpan.FromMinutes(1),
            said: said.Add,
            lost: _ => Task.FromResult<string?>("its line predates it"));

        started.ShouldBeTrue();
        starts.ShouldBe(2);
        System.Diagnostics.Stopwatch.GetElapsedTime(began).ShouldBeLessThan(TimeSpan.FromSeconds(30));
        said.ShouldHaveSingleItem().ShouldContain("its line predates it");
    }

    [Fact]
    public async Task AStartNotLost_IsWaitedFor()
    {
        var asked = 0;

        var started = await ReaperStart.RunAsync(
            start: async _ => await Eventually.Until(() => Volatile.Read(ref asked) >= 2, "the start to be asked after twice"),
            removeLeftover: _ => Task.CompletedTask,
            attempts: 1,
            CancellationToken.None,
            lost: _ =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult<string?>(null);
            });

        started.ShouldBeTrue();
    }

    [Fact]
    public void ALineStampedBeforeTheContainerWasMade_IsOneItsStartNeverSees()
    {
        var made = new DateTime(2026, 12, 6, 23, 6, 40, 657, DateTimeKind.Utc);

        ReaperStart.Unseen(["2026-12-06T23:06:39.468086536Z time=2026-12-06T23:06:39.467Z level=INFO msg=Started address=[::]:8080"], made)
            .ShouldNotBeNull().ShouldContain("23:06:39.468");
        ReaperStart.Unseen(["2026-12-06T23:06:40.9Z time=2026-12-06T23:06:40.900Z level=INFO msg=Started address=[::]:8080"], made)
            .ShouldBeNull();
        ReaperStart.Unseen(["2026-12-06T23:06:39.468086536Z time=2026-12-06T23:06:39.467Z level=INFO msg=starting port=8080"], made)
            .ShouldBeNull();
    }

    [Fact]
    public async Task AReaperThatNeverStarts_IsGivenUpOnAfterItsAttempts_WithoutThrowing()
    {
        var starts = 0;
        var removals = 0;

        var started = await ReaperStart.RunAsync(
            _ =>
            {
                starts++;
                throw new InvalidOperationException("no docker");
            },
            _ =>
            {
                removals++;
                return Task.CompletedTask;
            },
            attempts: 3,
            CancellationToken.None);

        started.ShouldBeFalse();
        starts.ShouldBe(3);
        removals.ShouldBe(3);
    }

    [Fact]
    public async Task ARemovalThatFails_StillLeavesTheNextAttempt()
    {
        var starts = 0;

        var started = await ReaperStart.RunAsync(
            _ => ++starts == 1 ? throw new InvalidOperationException("first") : Task.CompletedTask,
            _ => throw new InvalidOperationException("nothing to remove"),
            attempts: 3,
            CancellationToken.None);

        started.ShouldBeTrue();
        starts.ShouldBe(2);
    }

    // What a pool thread hands the pool goes on its own queue, taken newest first: collections launched from
    // one were at times run last first, and the run passed half a minute late.
    [Fact]
    public async Task TheCollections_AreLaunchedFromAThreadThatIsNoneOfThePools_WhoeverAsks()
    {
        var launchedOn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Task.Run(() =>
        {
            Thread.CurrentThread.IsThreadPoolThread.ShouldBeTrue();
            CollectionsLaunch.OffThePool(() => launchedOn.SetResult(Thread.CurrentThread.IsThreadPoolThread));
        });

        (await launchedOn.Task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeFalse();
    }
}