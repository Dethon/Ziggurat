using System.Reflection;
using Docker.DotNet;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Tests.ReaperFirstTestFramework", "Tests")]

namespace Tests;

// Testcontainers starts its reaper (Ryuk) the first time anything starts a container, under a name fixed
// for the process: testcontainers-ryuk-<session>. Once in about sixty runs that first start failed ("Could
// not find resource 'DockerContainer'") and left its container behind under that name, and every later
// start in the run met Docker's Conflict on it: 614 tests failed in a millisecond each. Started here once,
// before any test runs, a failed start has its leftover removed by name and is tried again, so the reaper
// every fixture then shares is one that came up.
internal static class ReaperStart
{
    // Each attempt has a span of its own: a start Docker never answered held the run's whole budget, and
    // every collection waited a minute before its first test. One that hangs is left, what it left behind
    // removed, and the next made.
    internal static async Task<bool> RunAsync(
        Func<CancellationToken, Task> start, Func<CancellationToken, Task> removeLeftover, int attempts,
        CancellationToken ct, TimeSpan? attemptSpan = null, Action<string>? said = null,
        Func<CancellationToken, Task<string?>>? lost = null)
    {
        foreach (var number in Enumerable.Range(1, attempts))
        {
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(attemptSpan ?? Timeout.InfiniteTimeSpan);
                // Waited for up to its span even if the start itself never looks at the token, and left as
                // soon as it is seen to be one that cannot end.
                var starting = start(attempt.Token);
                var seenLost = SeenLostAsync(lost, attempt.Token);
                try
                {
                    if (await Task.WhenAny(starting, seenLost).WaitAsync(attempt.Token) == seenLost && !starting.IsCompleted)
                    {
                        throw new InvalidOperationException(await seenLost);
                    }

                    await starting;
                    return true;
                }
                finally
                {
                    await attempt.CancelAsync();
                }
            }
            catch (Exception ended) when (!ct.IsCancellationRequested)
            {
                // Said, since the run goes on as if nothing happened: a start that hung its whole span is
                // otherwise a green run that much longer, with nothing to say why.
                said?.Invoke(
                    $"The reaper's start, attempt {number} of {attempts}, was given up after "
                    + $"{System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalSeconds:0.0} s: {ended.GetType().Name}: {ended.Message}");
                try
                {
                    await removeLeftover(ct);
                }
                catch (Exception)
                {
                    // Nothing was left under the name, or Docker cannot be asked; the next start says which.
                }
            }
        }

        return false;
    }

    private static readonly TimeSpan _lookEvery = TimeSpan.FromMilliseconds(100);

    private static async Task<string> SeenLostAsync(Func<CancellationToken, Task<string?>>? lost, CancellationToken ct)
    {
        try
        {
            while (lost is not null)
            {
                await Task.Delay(_lookEvery, ct);
                if (await lost(ct) is { } why)
                {
                    return why;
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The attempt ended first.
        }

        return await new TaskCompletionSource<string>().Task.WaitAsync(ct);
    }

    // Testcontainers waits for the reaper's "Started" among the lines Docker has of it since its creation,
    // and Docker's clock steps back here (1.3 s, every half minute): a reaper made just before a step says
    // "Started" at a time before it was made, and the wait never ends. Some start in every 25 to 130 made in
    // a row was given up; each of the four whose times were read had its line stamped a second and more
    // before its creation, and the rest had a reaper up and listening that nobody had connected to.
    internal static string? Unseen(IEnumerable<string> stampedLines, DateTime made) =>
        stampedLines
            .Where(line => line.Contains("msg=Started", StringComparison.Ordinal))
            .Select(line => _stamp.Match(line))
            .Where(stamp => stamp.Success)
            .Select(stamp => DateTime.Parse(
                $"{stamp.Groups[1].Value}Z", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal))
            .Where(said => said < made.ToUniversalTime())
            .Select(said => $"the reaper said it had started at {said:O}, before its container was made at {made.ToUniversalTime():O} "
                + "(the clock stepped back between the two), and a wait that reads its lines from its creation never sees that")
            .FirstOrDefault();

    // Told as each line is read: a Progress<T> hands its lines to the thread pool, and they arrived out of
    // order or after they were asked for.
    private sealed class Told(Action<string> line) : IProgress<string>
    {
        public void Report(string value) => line(value);
    }

    // Docker stamps to the nanosecond, three digits more than a DateTime reads.
    private static readonly System.Text.RegularExpressions.Regex _stamp = new(@"^(\S+?T[\d:]+(?:\.\d{1,7})?)\d*Z ");

    private static async Task<string?> UnseenAsync(string name, CancellationToken ct)
    {
        try
        {
            using var client = new DockerClientBuilder().Build();
            var container = await client.Containers.InspectContainerAsync(name, ct);
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await client.Containers.GetContainerLogsAsync(
                name, new Docker.DotNet.Models.ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Timestamps = true },
                new Told(lines.Enqueue), ct);
            return Unseen(lines, container.Created);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Not made yet, or Docker cannot be asked: nothing is known of it, and the start goes on.
            return null;
        }
    }

    // What Testcontainers says of a start as it makes it, kept for the attempt that is given up.
    private sealed class StartSteps : Microsoft.Extensions.Logging.ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _told = new();
        private readonly System.Diagnostics.Stopwatch _since = System.Diagnostics.Stopwatch.StartNew();

        public void Tell(string what) => _told.Enqueue($"{_since.Elapsed.TotalSeconds:0.00} s {what}");

        public string Told() => string.Join(" | ", _told);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Tell($"{formatter(state, exception)}{(exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})")}");
    }

    // What the start that was given up left behind, before it is removed: the one hang seen left nothing to
    // say why (its container was removed unread), and the next one says how far the reaper had come.
    private static async Task<string> LeftoverAsync(IDockerClient client, string name, CancellationToken ct)
    {
        try
        {
            var container = await client.Containers.InspectContainerAsync(name, ct);
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await client.Containers.GetContainerLogsAsync(
                name, new Docker.DotNet.Models.ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Timestamps = true, Tail = "20" },
                new Told(lines.Enqueue), ct);
            return $"The reaper's container, made at {container.Created:O} and started at {container.State.StartedAt}, was {container.State.Status} (ports "
                + $"{string.Join(", ", container.NetworkSettings.Ports.Select(p => $"{p.Key}->{string.Join("/", (p.Value ?? []).Select(b => b.HostPort))}"))}), "
                + $"and had said: {string.Join(" | ", lines)}";
        }
        catch (Exception unread) when (!ct.IsCancellationRequested)
        {
            return $"The reaper's container could not be read: {unread.GetType().Name}: {unread.Message}";
        }
    }

    // A run with no Docker (the unit tests alone, anywhere) gives up inside the timeout and carries on:
    // the tests that need a container fail as they would have, and nothing else waits on it.
    internal static async Task StartDefaultAsync(Action<string>? said = null)
    {
        if (!TestcontainersSettings.ResourceReaperEnabled)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var endpoint = TestcontainersSettings.OS.DockerEndpointAuthConfig;
        if (endpoint is null)
        {
            return;
        }

        var steps = new StartSteps();
        ResourceReaper.StateChanged += (_, state) => steps.Tell($"reaper {state.State}");
        await RunAsync(
            ct => ResourceReaper.GetAndStartDefaultAsync(endpoint, steps, ct: ct),
            async ct =>
            {
                using var client = new DockerClientBuilder().Build();
                var name = $"testcontainers-ryuk-{ResourceReaper.DefaultSessionId:D}";
                said?.Invoke($"How far the start had come: {steps.Told()}");
                said?.Invoke(await LeftoverAsync(client, name, ct));
                await client.Containers.RemoveContainerAsync(
                    name, new Docker.DotNet.Models.ContainerRemoveParameters { Force = true }, ct);
            },
            // A start takes 1.7 s here, every time it was read. One that hung was given twenty, and a run that
            // met it passed twenty seconds late (116 s, once in some two hundred runs).
            attempts: 5,
            cts.Token,
            attemptSpan: TimeSpan.FromSeconds(5),
            said,
            ct => UnseenAsync($"testcontainers-ryuk-{ResourceReaper.DefaultSessionId:D}", ct));
    }
}

// xUnit v2's one place to run something before every test of the assembly, and only when tests run:
// discovery never reaches it.
public sealed class ReaperFirstTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(
        AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            try
            {
                await ReaperStart.StartDefaultAsync(Say);
            }
            catch (Exception)
            {
                // No Docker to find, say: the run goes ahead, and a test that needed it says so itself.
            }

            // From a thread that is none of the pool's. xUnit hands every collection to the pool as it walks
            // them in order, and work a pool thread hands over goes on that thread's own queue, which it takes
            // from newest first: after the wait above this is a pool thread, and when the others were busy as
            // it finished, it took the collections last first. The classes ordered last then held the threads
            // while the long chains waited, and a run so started passed half a minute late.
            CollectionsLaunch.OffThePool(() => base.RunTestCases(testCases, executionMessageSink, executionOptions));
        }

        void Say(string what) => DiagnosticMessageSink.OnMessage(new DiagnosticMessage(what));
    }
}

internal static class CollectionsLaunch
{
    internal static void OffThePool(Action launch) =>
        new Thread(() => launch()) { IsBackground = true, Name = "collections, in order" }.Start();
}