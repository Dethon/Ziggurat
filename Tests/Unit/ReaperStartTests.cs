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
            (_, _) => ++starts == 1 ? throw new InvalidOperationException("Could not find resource 'DockerContainer'") : Task.CompletedTask,
            (_, _) =>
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
            (_, ct) => ++starts == 1 ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask,
            (_, _) =>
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
            start: (_, _) => said.Count == 0 ? throw new InvalidOperationException("no such container") : Task.CompletedTask,
            removeLeftover: (_, _) => Task.CompletedTask,
            attempts: 3,
            CancellationToken.None,
            said: said.Add);

        said.Count.ShouldBe(1);
        said[0].ShouldContain("attempt 1");
        said[0].ShouldContain("no such container");
    }

    // The reaper is ready when it has taken the session it is to watch, and it watches for as long as the
    // connection that told it stays open: a run that is killed drops it, and the reaper clears up.
    [Fact]
    public async Task TheReaper_IsToldTheSession_OnAConnectionThatIsKept()
    {
        using var reaper = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        reaper.Start();
        var port = ((System.Net.IPEndPoint)reaper.LocalEndpoint).Port;
        var told = Task.Run(async () =>
        {
            var connection = await reaper.AcceptTcpClientAsync();
            var line = await new StreamReader(connection.GetStream()).ReadLineAsync();
            await connection.GetStream().WriteAsync("ACK\n"u8.ToArray());
            return (connection, line);
        });

        using var held = await ReaperStart.RegisterAsync("127.0.0.1", port, "label=session=one", CancellationToken.None);

        var (connection, line) = await told;
        using var _ = connection;
        line.ShouldBe("label=session=one");
        held.Connected.ShouldBeTrue();
    }

    // Its port is published before it listens: a connection taken and dropped unanswered is made again.
    [Fact]
    public async Task AReaperThatDropsTheFirstConnection_IsDialledAgain()
    {
        using var reaper = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        reaper.Start();
        var port = ((System.Net.IPEndPoint)reaper.LocalEndpoint).Port;
        var answered = Task.Run(async () =>
        {
            (await reaper.AcceptTcpClientAsync()).Dispose();
            var second = await reaper.AcceptTcpClientAsync();
            await new StreamReader(second.GetStream()).ReadLineAsync();
            await second.GetStream().WriteAsync("ACK\n"u8.ToArray());
            return second;
        });

        using var held = await ReaperStart.RegisterAsync("127.0.0.1", port, "label=session=one", CancellationToken.None);

        using var second = await answered;
        held.Connected.ShouldBeTrue();
    }

    [Fact]
    public async Task AReaperThatNeverStarts_IsGivenUpOnAfterItsAttempts_WithoutThrowing()
    {
        var starts = 0;
        var removals = 0;

        var started = await ReaperStart.RunAsync(
            (_, _) =>
            {
                starts++;
                throw new InvalidOperationException("no docker");
            },
            (_, _) =>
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

    // A start given up at its span left a container Docker would not remove, every later attempt met
    // Docker's Conflict on its name inside a tenth of a second, and the run went on with no reaper: five
    // Redis containers outlived a green run by hours. Each attempt has a name of its own, and a leftover
    // that stays is said.
    [Fact]
    public async Task ALeftoverThatCannotBeRemoved_KeepsItsName_AndTheNextAttemptTakesAnother()
    {
        var said = new List<string>();
        var started = new List<int>();
        var removed = new List<int>();

        var up = await ReaperStart.RunAsync(
            (attempt, _) =>
            {
                started.Add(attempt);
                return attempt == 1 ? throw new InvalidOperationException("first") : Task.CompletedTask;
            },
            (attempt, _) =>
            {
                removed.Add(attempt);
                throw new InvalidOperationException("removal of the container is already in progress");
            },
            attempts: 3,
            CancellationToken.None,
            said: said.Add);

        up.ShouldBeTrue();
        started.ShouldBe([1, 2]);
        removed.ShouldBe([1]);
        ReaperStart.NameOf(2).ShouldNotBe(ReaperStart.NameOf(1));
        said.ShouldContain(line => line.Contains("removal of the container is already in progress"));
    }

    // The tests are not held for a reaper Docker is slow to start, and a run is not left without one
    // either: one registered at any moment before the run dies clears up everything the run made.
    [Fact]
    public async Task AReaperThatDidNotStartBeforeTheTests_IsStartedBesideThem()
    {
        var said = new List<string>();
        var started = new List<int>();

        var beside = await ReaperStart.RunThenKeepOnAsync(
            (attempt, _) =>
            {
                started.Add(attempt);
                return attempt < 4 ? throw new InvalidOperationException("docker is busy") : Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            before: 2,
            beside: 5,
            pause: TimeSpan.Zero,
            CancellationToken.None,
            said: said.Add);

        started.Take(2).ShouldBe([1, 2]);
        (await beside.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();
        started.ShouldBe([1, 2, 3, 4]);
        said.ShouldContain(line => line.Contains("beside the tests"));
    }

    [Fact]
    public async Task AReaperStartedBeforeTheTests_IsNotStartedAgainBesideThem()
    {
        var starts = 0;

        var beside = await ReaperStart.RunThenKeepOnAsync(
            (_, _) =>
            {
                starts++;
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            before: 2,
            beside: 5,
            pause: TimeSpan.Zero,
            CancellationToken.None);

        (await beside).ShouldBeTrue();
        starts.ShouldBe(1);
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