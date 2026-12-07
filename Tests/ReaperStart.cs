using System.Net.Sockets;
using System.Reflection;
using Docker.DotNet;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Tests.ReaperFirstTestFramework", "Tests")]

namespace Tests;

// The reaper (Ryuk) removes what a run that was killed left behind, and it is started here once, before any
// test runs. Testcontainers starts its own the first time anything starts a container, under a name fixed
// for the process: once in about sixty runs that first start failed ("Could not find resource
// 'DockerContainer'") and left its container behind under that name, and every later start in the run met
// Docker's Conflict on it: 614 tests failed in a millisecond each. A failed start here has its leftover
// removed by name and is tried again, so the reaper every fixture then shares is one that came up.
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

    private const string Image = "testcontainers/ryuk:0.14.0";

    private static string Name => $"testcontainers-ryuk-{ResourceReaper.DefaultSessionId:D}";

    // The one filter the reaper is given: the label TestContainers puts on every container and network.
    private static string Watched => $"label={ResourceReaper.ResourceReaperSessionLabel}={ResourceReaper.DefaultSessionId:D}";

    private static bool _wanted;

    // Held for the life of the process: the reaper clears up ten seconds after it closes.
    private static TcpClient? _held;

    // Testcontainers' own reaper is turned off as the assembly loads, before anything builds a container,
    // and the suite starts one itself. Testcontainers waits for its reaper's "Started" among the lines
    // Docker has of it since its creation, by a clock that steps back here (1.3 s, every half minute): a
    // reaper made just before a step is stamped as starting before it was made, and the wait never ends
    // (some start in every 25 to 130; a run that met one passed 116 s long). It also looks for the line a
    // second apart, so a start took 1.7 s where the reaper is up and answering in half a second. Here the
    // reaper is ready when it has acknowledged the session, which no clock is asked about.
    //
    // With its reaper off Testcontainers labels nothing with the session, and removes nothing it disposes
    // of: TestContainers puts the label back on what it builds, and everything is built there.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void TakeOver()
    {
        _wanted = TestcontainersSettings.ResourceReaperEnabled;
        TestcontainersSettings.ResourceReaperEnabled = false;
    }

    // A run with no Docker (the unit tests alone, anywhere) gives up inside the timeout and carries on:
    // the tests that need a container fail as they would have, and nothing else waits on it.
    internal static async Task StartDefaultAsync(Action<string>? said = null)
    {
        if (!_wanted)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var client = new DockerClientBuilder().Build();
        await RunAsync(
            ct => StartAsync(client, ct),
            async ct =>
            {
                _held?.Dispose();
                said?.Invoke(await LeftoverAsync(client, Name, ct));
                await client.Containers.RemoveContainerAsync(
                    Name, new Docker.DotNet.Models.ContainerRemoveParameters { Force = true }, ct);
            },
            // A start takes half a second here. One that hung was once given twenty, and the run that met it
            // passed twenty seconds late.
            attempts: 5,
            cts.Token,
            attemptSpan: TimeSpan.FromSeconds(5),
            said);
    }

    private static async Task StartAsync(IDockerClient client, CancellationToken ct)
    {
        var made = await CreateAsync(client, ct);
        await client.Containers.StartContainerAsync(made, new Docker.DotNet.Models.ContainerStartParameters(), ct);
        var published = (await client.Containers.InspectContainerAsync(made, ct)).NetworkSettings?.Ports?[Port]?[0].HostPort
            ?? throw new InvalidOperationException("The reaper's port was not published.");
        _held = await RegisterAsync(TestContainers.DialledHost, int.Parse(published), Watched, ct);
    }

    private const string Port = "8080/tcp";

    private static async Task<string> CreateAsync(IDockerClient client, CancellationToken ct)
    {
        // The socket the reaper clears up through, where Testcontainers' own setting says the daemon's is.
        var socket = Environment.GetEnvironmentVariable("TESTCONTAINERS_DOCKER_SOCKET_OVERRIDE") ?? "/var/run/docker.sock";
        var reaper = new Docker.DotNet.Models.CreateContainerParameters
        {
            Image = Image,
            Name = Name,
            Labels = new Dictionary<string, string>
            {
                [TestContainers.ProjectLabel] = TestContainers.ProjectName,
                [TestContainers.ServiceLabel] = "ryuk"
            },
            ExposedPorts = new Dictionary<string, Docker.DotNet.Models.EmptyStruct> { [Port] = default },
            HostConfig = new Docker.DotNet.Models.HostConfig
            {
                AutoRemove = true,
                Binds = [$"{socket}:/var/run/docker.sock"],
                PortBindings = new Dictionary<string, IList<Docker.DotNet.Models.PortBinding>>
                {
                    [Port] = [new Docker.DotNet.Models.PortBinding { HostPort = "" }]
                }
            }
        };
        try
        {
            return (await client.Containers.CreateContainerAsync(reaper, ct)).ID;
        }
        catch (DockerImageNotFoundException)
        {
            // A machine that never ran the suite: Testcontainers pulled its reaper's image unasked.
            await client.Images.CreateImageAsync(
                new Docker.DotNet.Models.ImagesCreateParameters { FromImage = Image }, null,
                new Told<Docker.DotNet.Models.JSONMessage>(_ => { }), ct);
            return (await client.Containers.CreateContainerAsync(reaper, ct)).ID;
        }
    }

    // The reaper's port is published before it listens, so a connection refused or dropped unanswered is
    // made again until the attempt's span ends it.
    internal static async Task<TcpClient> RegisterAsync(string host, int port, string filter, CancellationToken ct)
    {
        while (true)
        {
            var connection = new TcpClient();
            try
            {
                await connection.ConnectAsync(host, port, ct);
                var stream = connection.GetStream();
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(filter + "\n"), ct);
                var answer = new byte[16];
                if (await stream.ReadAsync(answer, ct) >= 3 && answer.AsSpan(0, 3).SequenceEqual("ACK"u8))
                {
                    return connection;
                }
            }
            catch (Exception refused) when (refused is SocketException or IOException)
            {
            }

            connection.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        }
    }

    // What the start that was given up left behind, before it is removed.
    private static async Task<string> LeftoverAsync(IDockerClient client, string name, CancellationToken ct)
    {
        try
        {
            var container = await client.Containers.InspectContainerAsync(name, ct);
            var lines = new List<string>();
            await client.Containers.GetContainerLogsAsync(
                name, new Docker.DotNet.Models.ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Timestamps = true, Tail = "20" },
                new Told<string>(lines.Add), ct);
            return $"The reaper's container, made at {container.Created:O} and started at {container.State?.StartedAt}, was {container.State?.Status} (ports "
                + $"{string.Join(", ", (container.NetworkSettings?.Ports ?? new Dictionary<string, IList<Docker.DotNet.Models.PortBinding>>()).Select(p => $"{p.Key}->{string.Join("/", (p.Value ?? []).Select(b => b.HostPort))}"))}), "
                + $"and had said: {string.Join(" | ", lines)}";
        }
        catch (Exception unread) when (!ct.IsCancellationRequested)
        {
            return $"The reaper's container could not be read: {unread.GetType().Name}: {unread.Message}";
        }
    }

    // Told as each is read: a Progress<T> hands what it is given to the thread pool, and lines arrived out
    // of order or after they were asked for.
    private sealed class Told<T>(Action<T> each) : IProgress<T>
    {
        public void Report(T value) => each(value);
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