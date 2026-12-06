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
        CancellationToken ct, TimeSpan? attemptSpan = null, Action<string>? said = null)
    {
        foreach (var number in Enumerable.Range(1, attempts))
        {
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(attemptSpan ?? Timeout.InfiniteTimeSpan);
                // Waited for up to its span even if the start itself never looks at the token.
                await start(attempt.Token).WaitAsync(attempt.Token);
                return true;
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

    // What the start that was given up left behind, before it is removed: the one hang seen left nothing to
    // say why (its container was removed unread), and the next one says how far the reaper had come.
    private static async Task<string> LeftoverAsync(IDockerClient client, string name, CancellationToken ct)
    {
        try
        {
            var container = await client.Containers.InspectContainerAsync(name, ct);
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await client.Containers.GetContainerLogsAsync(
                name, new Docker.DotNet.Models.ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Tail = "20" },
                new Progress<string>(lines.Enqueue), ct);
            return $"The reaper's container was {container.State.Status} (ports "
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

        await RunAsync(
            ct => ResourceReaper.GetAndStartDefaultAsync(endpoint, NullLogger.Instance, ct: ct),
            async ct =>
            {
                using var client = new DockerClientBuilder().Build();
                var name = $"testcontainers-ryuk-{ResourceReaper.DefaultSessionId:D}";
                said?.Invoke(await LeftoverAsync(client, name, ct));
                await client.Containers.RemoveContainerAsync(
                    name, new Docker.DotNet.Models.ContainerRemoveParameters { Force = true }, ct);
            },
            // A start takes 1.7 s here, every time it was read. One that hung was given twenty, and a run that
            // met it passed twenty seconds late (116 s, once in some two hundred runs).
            attempts: 5,
            cts.Token,
            attemptSpan: TimeSpan.FromSeconds(5),
            said);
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