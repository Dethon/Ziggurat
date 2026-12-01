using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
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
    private const int Port = 8080;
    private const string FilesMount = "/files";

    private IContainer? _container;

    // A host directory mounted at /files, for the one test that fills the container's file cache.
    public string? Files { get; init; }

    public Uri Address => new($"ws://{Container.Hostname}:{Container.GetMappedPublicPort(Port)}/");

    private IContainer Container => _container ?? throw new InvalidOperationException("the apps runner is not started");

    public async Task InitializeAsync()
    {
        using var building = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await CheckoutImages.EnsureAsync(TestHelpers.FindSolutionRoot(), E2EImages.AppsRunner, building.Token);
        var shipped = DeploymentFiles.Compose().Service("apps-runner");
        var builder = TestContainers.Container(E2EImages.AppsRunner.ImageName, "apps-runner");
        _container = (Files is null ? builder : builder.WithBindMount(Files, FilesMount, AccessMode.ReadWrite))
            .WithPortBinding(Port, true)
            .WithCreateParameterModifier(create =>
            {
                ArgumentNullException.ThrowIfNull(create.HostConfig);
                create.HostConfig.Memory = shipped.MemoryLimit;
                create.HostConfig.MemorySwap = shipped.MemoryAndSwapLimit;
                create.HostConfig.OomScoreAdj = shipped.OomScoreAdjustment;
                create.HostConfig.PidsLimit = shipped.PidsLimit;
                create.HostConfig.Ulimits =
                    [new Ulimit { Name = "memlock", Soft = shipped.LockedMemoryLimit, Hard = shipped.LockedMemoryLimit }];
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

    // Fills the container's file cache with this much, written there and synced, so that all of it can be given
    // back. Answers what the container then holds in all, in bytes.
    public async Task<long> CacheFilesAsync(int megabytes)
    {
        var filled = await Container.ExecAsync(
            ["sh", "-c", $"dd if=/dev/zero of={FilesMount}/cached bs=1M count={megabytes} conv=fsync && cat /sys/fs/cgroup/memory.current"]);
        filled.ExitCode.ShouldBe(0, filled.Stderr);
        return long.Parse(filled.Stdout.Trim());
    }

    // How many scripts' processes there are, whatever the launcher says of them.
    public async Task<int> ScriptsAsync()
    {
        var found = await Container.ExecAsync(["pidof", "deno"]);
        return found.Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length - 1;
    }

    // How much of itself the launcher keeps in memory for good, in bytes, and how much Deno's own files come to.
    public async Task<(long Kept, long Files)> KeptInMemoryAsync()
    {
        var said = await Container.ExecAsync(
            ["sh", "-c", "grep VmLck /proc/$(pidof deno)/status | tr -dc 0-9; echo; cat /bin/deno /usr/local/lib/glibc/* | wc -c"]);
        said.ExitCode.ShouldBe(0, said.Stderr);
        var lines = said.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return (long.Parse(lines[0]) * 1024, long.Parse(lines[1]));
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
}