using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using Tests.Unit.Deployment;

namespace Tests.Integration.AppsRunner;

// A runner takes one script at a time, so the tests sharing one wait for each other: four lanes with a
// runner each, the memory gate's apart from the rest since it fills its container. Every name holds
// "AppsRunner", which HeavyFirstCollectionOrderer starts early.
public static class AppsRunnerLanes
{
    public const string Protocol = "AppsRunner protocol";
    public const string Memory = "AppsRunner memory";
    public const string Scripts = "AppsRunner scripts";
    public const string Checks = "AppsRunner checks";
}

[CollectionDefinition(AppsRunnerLanes.Protocol)]
public class AppsRunnerProtocolLane : ICollectionFixture<AppsRunnerContainer>;

[CollectionDefinition(AppsRunnerLanes.Memory)]
public class AppsRunnerMemoryLane : ICollectionFixture<AppsRunnerContainer>;

[CollectionDefinition(AppsRunnerLanes.Scripts)]
public class AppsRunnerScriptsLane : ICollectionFixture<AppsRunnerContainer>;

[CollectionDefinition(AppsRunnerLanes.Checks)]
public class AppsRunnerChecksLane : ICollectionFixture<AppsRunnerContainer>;

// The apps runner's real image, built from its own directory and started under the limits and the
// hardening compose ships it with, read off the compose file: a test against a looser container would
// prove nothing about the deployed one. One container for every test of a lane.
public sealed class AppsRunnerContainer : IAsyncLifetime
{
    private const string Image = "apps-runner-tests:latest";
    private const int Port = 8080;

    // Once, whichever lane is first.
    private static readonly Lazy<Task> _built = new(BuildAsync);

    private IContainer? _container;

    public Uri Address => new($"ws://{Container.Hostname}:{Container.GetMappedPublicPort(Port)}/");

    private IContainer Container => _container ?? throw new InvalidOperationException("the apps runner is not started");

    public async Task InitializeAsync()
    {
        await _built.Value;
        var shipped = DeploymentFiles.Compose().Service("apps-runner");
        _container = TestContainers.Container(Image, "apps-runner")
            .WithPortBinding(Port, true)
            .WithCreateParameterModifier(create =>
            {
                ArgumentNullException.ThrowIfNull(create.HostConfig);
                create.HostConfig.Memory = shipped.MemoryLimit;
                create.HostConfig.MemorySwap = shipped.MemoryAndSwapLimit;
                create.HostConfig.OomScoreAdj = shipped.OomScoreAdjustment;
                create.HostConfig.PidsLimit = shipped.PidsLimit;
                create.HostConfig.ReadonlyRootfs = shipped.ReadOnly;
                create.HostConfig.Init = shipped.Init;
                create.HostConfig.CapDrop = [.. shipped.CapDrop];
                create.HostConfig.SecurityOpt = [.. shipped.SecurityOpt];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                request => request.ForPort(Port).ForPath("/health"),
                wait => wait.WithTimeout(ContainerReadiness.Budget).WithInterval(ContainerReadiness.Interval)))
            .Build();
        await _container.StartAsync();
    }

    // How many processes of the container the kernel has ended for memory, by its own count.
    public async Task<int> KilledForMemoryAsync()
    {
        var events = await Container.ExecAsync(["cat", "/sys/fs/cgroup/memory.events"]);
        return int.Parse(events.Stdout.Split('\n').Single(line => line.StartsWith("oom_kill ", StringComparison.Ordinal))["oom_kill ".Length..]);
    }

    // How many scripts' processes there are, whatever the launcher says of them.
    public async Task<int> ScriptsAsync()
    {
        var found = await Container.ExecAsync(["pidof", "deno"]);
        return found.Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length - 1;
    }

    // Whether the launcher's own user can read a file here, as a script's process could but for its permissions.
    public async Task<bool> ReadsAsync(string path) => (await Container.ExecAsync(["cat", path])).ExitCode == 0;

    // Which launcher this is, its process and when that started: another would be another. It is the one
    // Deno here while no script runs.
    public async Task<string> LauncherAsync()
    {
        var found = await Container.ExecAsync(["sh", "-c", "set -- $(pidof deno); [ $# -eq 1 ] && echo \"$1 $(cut -d' ' -f22 /proc/$1/stat)\""]);
        found.ExitCode.ShouldBe(0, $"one Deno, the launcher: {found.Stdout}{found.Stderr}");
        return found.Stdout.Trim();
    }

    public Task DisposeAsync() => _container?.DisposeAsync().AsTask() ?? Task.CompletedTask;

    // The context is the runner's own directory, as compose builds it. A build with nothing to do is a
    // second, so it is asked every run rather than guessed at from file times.
    private static async Task BuildAsync()
    {
        var context = Path.Combine(TestHelpers.FindSolutionRoot(), "DockerCompose", "apps-runner");
        using var build = Process.Start(new ProcessStartInfo("docker", ["build", "--quiet", "--tag", Image, context])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, Environment = { ["DOCKER_BUILDKIT"] = "1" }
        }) ?? throw new InvalidOperationException("docker did not start");
        var output = build.StandardOutput.ReadToEndAsync();
        var error = build.StandardError.ReadToEndAsync();
        await build.WaitForExitAsync();
        await output;
        if (build.ExitCode != 0)
        {
            throw new InvalidOperationException($"the apps runner's image did not build: {await error}");
        }
    }
}