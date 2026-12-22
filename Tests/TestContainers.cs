using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Tests.Integration.Fixtures;

namespace Tests;

// Every container and network the suite starts, under one name in Docker Desktop.
//
// Docker Desktop groups by the compose project label, and Testcontainers writes none — so a run
// scattered its dozen containers through the flat list, mixed in with whatever the machine was
// already running, and telling a leaked test container from a real one meant reading image names.
// Labelling them all with one project name is enough for Docker Desktop to fold them into a single
// expandable group, and costs nothing at runtime: the label is metadata the daemon stores and
// nothing in the suite reads back.
//
// The service label is what names the row inside that group, so it is worth passing something
// readable; without it Docker Desktop falls back to the container's own random name.
internal static class TestContainers
{
    public const string ProjectName = "ziggurat_tests";
    public const string ProjectLabel = "com.docker.compose.project";
    public const string ServiceLabel = "com.docker.compose.service";

    public static ContainerBuilder Container(string image, string? service = null) =>
        Label(new ContainerBuilder(image), service ?? ServiceNameOf(image));

    public static ContainerBuilder Container(IImage image, string? service = null) =>
        Label(new ContainerBuilder(image), service ?? ServiceNameOf(image.FullName));

    public static NetworkBuilder Network() =>
        new NetworkBuilder().WithLabel(ProjectLabel, ProjectName).WithLabel(ResourceReaper.ResourceReaperSessionLabel, Session);

    // What the suite's reaper watches (ReaperStart), and what has Testcontainers remove a container or a
    // network it disposes of rather than stop it. Testcontainers writes it itself only while its own reaper
    // is on, which the suite turns off.
    private static string Session => ResourceReaper.DefaultSessionId.ToString("D");

    // The host a test's own process dials a container it started at — Testcontainers answers the same
    // for every container of a run, before one exists — and so the name a server in such a container
    // must answer to as a call token's audience.
    public static string DialledHost => _dialledHost.Value;

    private static readonly Lazy<string> _dialledHost = new(() => new ContainerBuilder("alpine:3").Build().Hostname);

    // A server container the test process itself dials, gated as compose gates one: it answers to the
    // host the test dials it at, and checks call tokens against the suite's agent key, which the test
    // process serves (TestJwks) since no agent of the stack's publishes one.
    public static ContainerBuilder WithCallTokensFromTheTestProcess(this ContainerBuilder builder) =>
        builder
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithEnvironment("MCP__AUDIENCE", DialledHost)
            .WithEnvironment("MCP__AGENTKEYSURL", TestJwks.AgentUrlFromContainers);

    // The same two labels for a container the suite starts by shelling out to `docker run`. It
    // needs them more than a Testcontainers one does: labels are inherited from the image, and the
    // images the fixtures reuse were built by the dev stack's compose project, which stamps its own
    // name onto them — so an unlabelled run appears in Docker Desktop under jackbot.
    //
    // And the reaper's own, which Testcontainers stamps on what it starts: without it a run that is killed
    // leaves the container up for good, since nothing is left to run the fixture's disposal.
    public static IEnumerable<string> LabelArgs(string service) =>
    [
        "--label", $"{ProjectLabel}={ProjectName}", "--label", $"{ServiceLabel}={service}",
        "--label", $"{ResourceReaper.ResourceReaperSessionLabel}={Session}"
    ];

    // Every container the suite starts also runs without the JIT's profile-guided instrumentation, as the
    // test host does (Tests.csproj): a server here lives for seconds, so the counting it does to optimise
    // later is all cost. Measured over a full run, the suite's .NET servers took a third less of the
    // machine without it. An image that is not .NET ignores the variable.
    private static ContainerBuilder Label(ContainerBuilder builder, string service) =>
        builder.WithLabel(ProjectLabel, ProjectName).WithLabel(ServiceLabel, service)
            .WithLabel(ResourceReaper.ResourceReaperSessionLabel, Session)
            .WithEnvironment("DOTNET_TieredPGO", "0");

    // "lscr.io/linuxserver/jackett:0.24.306" -> "jackett". Registry, path and tag say nothing about
    // which of the suite's services this container is.
    private static string ServiceNameOf(string image)
    {
        var withoutTag = image.Split('@')[0];
        var lastColon = withoutTag.LastIndexOf(':');
        var lastSlash = withoutTag.LastIndexOf('/');
        if (lastColon > lastSlash)
        {
            withoutTag = withoutTag[..lastColon];
        }

        return withoutTag[(withoutTag.LastIndexOf('/') + 1)..];
    }

    // A container that runs one command and exits — a probe reading a volume — is ready once it has
    // exited, and is never expected to be running: the readiness check that wants it running raced its
    // exit, and on a full suite timed out on a probe of a few milliseconds. Bounded by the fixtures'
    // budget, since a busy Docker takes what it takes to start even this.
    public static IWaitForContainerOS OneShot() =>
        Wait.ForUnixContainer().AddCustomWaitStrategy(new UntilExited(),
            strategy => strategy.WithMode(WaitStrategyMode.OneShot).WithTimeout(ContainerReadiness.Budget));

    // Testcontainers gives Docker a fixed 15 s to answer its first look at a container it started, whatever the
    // wait strategy allows. It says Starting once that look is answered, so a timeout before then is a busy Docker
    // and is asked again: on one already up that is only the look, and a one-shot that has exited runs once more.
    public static async Task StartPatientlyAsync(this IContainer container, CancellationToken ct = default)
    {
        var began = Stopwatch.GetTimestamp();
        var answered = false;
        container.Starting += (_, _) => answered = true;
        while (true)
        {
            try
            {
                await container.StartAsync(ct);
                return;
            }
            catch (TimeoutException) when (!answered && Stopwatch.GetElapsedTime(began) < ContainerReadiness.Budget)
            {
                Console.Error.WriteLine($"[containers] Docker had not answered for {container.Name} in 15 s; asked again.");
            }
        }
    }

    // A container that is ready once it has said so, looked for in the whole of its log, however the clock
    // steps as it starts. For one started once: a container started again still holds what it said before.
    public static IWaitForContainerOS Logged(string line) =>
        Wait.ForUnixContainer().AddCustomWaitStrategy(new UntilLogged(line));

    internal sealed class UntilLogged(string line) : IWaitUntil
    {
        public async Task<bool> UntilAsync(IContainer container)
        {
            var (stdout, stderr) = await container.GetLogsAsync(timestampsEnabled: false);
            return stdout.Contains(line, StringComparison.Ordinal) || stderr.Contains(line, StringComparison.Ordinal);
        }
    }

    private sealed class UntilExited : IWaitUntil
    {
        public Task<bool> UntilAsync(IContainer container) =>
            Task.FromResult(container.State == TestcontainersStates.Exited);
    }
}