using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Domain.Channels;
using Domain.Tools.Files;
using Infrastructure.Clients.Bash;
using Shouldly;
using Xunit;

namespace Tests.Unit.Infrastructure;

public class BashRunnerTests
{
    private readonly BashRunnerOptions _settings = new()
    {
        ContainerRoot = "/",
        DefaultTimeoutSeconds = 2,
        MaxTimeoutSeconds = 3,
        OutputCapBytes = 1024
    };

    private static void SkipIfNotLinux()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Linux), "BashRunner requires Linux");
    }

    [SkippableFact]
    public async Task RunAsync_SimpleCommand_ReturnsStdoutAndZeroExit()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync("", "echo hello", null, null, null, CancellationToken.None)).ToNode();

        result["exitCode"]!.GetValue<int>().ShouldBe(0);
        result["stdout"]!.GetValue<string>().ShouldBe("hello\n");
        result["timedOut"]!.GetValue<bool>().ShouldBeFalse();
        result["truncated"]!.GetValue<bool>().ShouldBeFalse();
    }

    [SkippableFact]
    public async Task RunAsync_NonZeroExit_ReturnedAsData()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync("", "false", null, null, null, CancellationToken.None)).ToNode();

        result["exitCode"]!.GetValue<int>().ShouldBe(1);
        result["timedOut"]!.GetValue<bool>().ShouldBeFalse();
    }

    // The reported working directory is the runner's half of the coordinate contract: it answers
    // relative to the root it was configured with, and the exec tool puts the mount point in front.
    // Asserted against a root that is not "/" — with the production root, every path is already
    // root-relative by accident and this would prove nothing.
    [SkippableFact]
    public async Task RunAsync_ReportsCwdRelativeToItsOwnContainerRoot()
    {
        SkipIfNotLinux();
        using var root = new TempRoot();
        Directory.CreateDirectory(Path.Combine(root.Path, "work"));
        var runner = new BashRunner(root.Options);

        var result = (await runner.RunAsync("work", "pwd", null, null, null, CancellationToken.None)).ToNode();

        result["cwd"]!.GetValue<string>().ShouldBe("work");
        result["stdout"]!.GetValue<string>().Trim().ShouldBe(Path.Combine(root.Path, "work"));
    }

    // The root round-trips as the empty path, which is what the mount point with a trailing slash
    // means once it is prefixed.
    [SkippableFact]
    public async Task RunAsync_AtTheContainerRoot_ReportsTheEmptyPath()
    {
        SkipIfNotLinux();
        using var root = new TempRoot();
        var runner = new BashRunner(root.Options);

        var result = (await runner.RunAsync("", "pwd", null, null, null, CancellationToken.None)).ToNode();

        result["cwd"]!.GetValue<string>().ShouldBe("");
        result["stdout"]!.GetValue<string>().Trim().ShouldBe(root.Path);
    }

    // An absolute path is a path under the root like any other. Taking it verbatim let a working
    // directory leave the mount the response is expressed in.
    [SkippableFact]
    public async Task RunAsync_AbsolutePath_ResolvesUnderTheContainerRoot()
    {
        SkipIfNotLinux();
        using var root = new TempRoot();
        Directory.CreateDirectory(Path.Combine(root.Path, "work"));
        var runner = new BashRunner(root.Options);

        var result = (await runner.RunAsync("/work", "pwd", null, null, null, CancellationToken.None)).ToNode();

        result["cwd"]!.GetValue<string>().ShouldBe("work");
        result["stdout"]!.GetValue<string>().Trim().ShouldBe(Path.Combine(root.Path, "work"));
    }

    // Traversal cannot buy what an absolute path no longer buys — and it is refused rather than
    // redirected, because answering for the root would report a directory nobody asked for.
    [SkippableFact]
    public async Task RunAsync_PathClimbingOutOfTheRoot_IsRefused()
    {
        SkipIfNotLinux();
        using var root = new TempRoot();
        var runner = new BashRunner(root.Options);

        var result = (await runner.RunAsync("../../etc", "pwd", null, null, null, CancellationToken.None)).ToNode();

        result["ok"]!.GetValue<bool>().ShouldBeFalse();
        result["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");
        result["message"]!.GetValue<string>().ShouldBe(PathJail.DeniedMessage);
    }

    [SkippableFact]
    public async Task RunAsync_NonExistentCwd_ReturnsErrorJson()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync("does/not/exist", "echo hi", null, null, null, CancellationToken.None)).ToNode();

        result["ok"]!.GetValue<bool>().ShouldBeFalse();
        result["errorCode"]!.GetValue<string>().ShouldBe("not_found");
        result["message"]!.GetValue<string>().ShouldContain("does not exist");
    }

    // The runner's own environment is the server's, which carries every deployment secret the
    // container was started with. A command handed an environment sees that and nothing else.
    [SkippableFact]
    public async Task RunAsync_WithAnEnvironment_TheCommandSeesOnlyThatEnvironment()
    {
        SkipIfNotLinux();
        // Unique per run, so planting it in this process cannot reach any other test.
        var planted = $"ZIGGURAT_PLANTED_{Guid.NewGuid():N}";
        System.Environment.SetEnvironmentVariable(planted, "leaked");
        try
        {
            var runner = new BashRunner(_settings with
            {
                Environment = new Dictionary<string, string>
                {
                    ["HOME"] = "/tmp",
                    ["PATH"] = "/usr/bin:/bin",
                    ["ZIGGURAT_MARKER"] = "kept"
                }
            });

            var result = (await runner.RunAsync("", "env", null, null, null, CancellationToken.None)).ToNode();

            var names = result["stdout"]!.GetValue<string>()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('=', 2)[0])
                .ToHashSet();
            names.ShouldContain("ZIGGURAT_MARKER");
            names.ShouldNotContain(planted);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(planted, null);
        }
    }

    // A login shell still finds what the person installed under their home, because the login
    // PATH is built from the environment the command is given, not from the server's.
    [SkippableFact]
    public async Task RunAsync_WithAMinimalEnvironment_ALoginShellStillHasAHomeAndAPath()
    {
        SkipIfNotLinux();
        using var root = new TempRoot();
        var runner = new BashRunner(root.Options with
        {
            Environment = CommandEnvironment.Minimal(root.Path, root.Path, _ => null)
        });

        var result = (await runner.RunAsync("", "echo $HOME; command -v bash", null, null, null, CancellationToken.None)).ToNode();

        result["exitCode"]!.GetValue<int>().ShouldBe(0);
        var lines = result["stdout"]!.GetValue<string>().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe(root.Path);
        lines[1].ShouldEndWith("/bash");
    }

    [SkippableFact]
    public async Task RunAsync_OutputExceedsCap_KeepsItsStartAndItsEnd_AndSaysWhatWasLeftOut()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync(
            "", "echo first; yes a | head -c 4096; echo; echo 'error: the last line'", null, null, null, CancellationToken.None)).ToNode();

        result["truncated"]!.GetValue<bool>().ShouldBeTrue();
        var stdout = result["stdout"]!.GetValue<string>();
        stdout.ShouldStartWith("first\n");
        stdout.ShouldEndWith("error: the last line\n");
        // 6 + 4096 + 1 + 21 bytes written, 1024 of them kept.
        stdout.ShouldContain("\n[3100 bytes left out here]\n");
    }

    [SkippableFact]
    public async Task RunAsync_TimeoutExceedsMax_ClampedToMax()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        // Max is 3s. Request 999s. Then `sleep 30` should still time out (clamped to 3s).
        var result = (await runner.RunAsync("", "sleep 30", timeoutSeconds: 999, null, null, CancellationToken.None)).ToNode();

        result["timedOut"]!.GetValue<bool>().ShouldBeTrue();
    }

    // The deadline is the command's, and what it leaves running is the command's too: the shell is gone at
    // once here, and something it started still holds its output. The last two have left the shell's tree, one of
    // them with nothing left on it to tell it by.
    [SkippableTheory]
    [InlineData("sleep 300 & echo started")]
    [InlineData("(sleep 300 &); echo started; sleep 300")]
    [InlineData("(env -i setsid sleep 60 &); echo started; sleep 300")]
    public async Task RunAsync_WhatACommandLeavesRunning_IsHeldToItsDeadline(string command)
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var run = runner.RunAsync("", command, timeoutSeconds: 1, null, null, CancellationToken.None);

        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(45)))).ShouldBe(run, "the command outlived its deadline");
        var result = (await run).ToNode();
        result["timedOut"]!.GetValue<bool>().ShouldBeTrue();
        result["exitCode"]!.GetValue<int>().ShouldBe(-1);
        result["stdout"]!.GetValue<string>().ShouldBe("started\n");
    }

    [SkippableFact]
    public async Task RunAsync_ATimeout_KillsWhatHasLeftTheShellsTree()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync(
            "", "(sleep 300 & echo $!); sleep 300", timeoutSeconds: 1, null, null, CancellationToken.None)).ToNode();

        var orphan = int.Parse(result["stdout"]!.GetValue<string>());
        await Eventually.Until(() => !Directory.Exists($"/proc/{orphan}"), "what the command left running to be killed");
    }

    // What it keeps running with its output sent elsewhere is no longer this call's, as before.
    [SkippableFact]
    public async Task RunAsync_ACommandThatEnds_IsAnswered_AndWhatItDetachedRunsOn()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync(
            "", "sleep 300 >/dev/null 2>&1 & echo $!", null, null, null, CancellationToken.None)).ToNode();

        result["timedOut"]!.GetValue<bool>().ShouldBeFalse();
        using var detached = System.Diagnostics.Process.GetProcessById(int.Parse(result["stdout"]!.GetValue<string>()));
        detached.HasExited.ShouldBeFalse();
        detached.Kill();
    }

    // The runner's own input is the terminal its operator started it in: a command that asks finds nothing there.
    [SkippableFact]
    public async Task RunAsync_ACommandThatReadsItsInput_FindsItEmpty()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync(
            "", "readlink /proc/self/fd/0; cat; echo done", null, null, null, CancellationToken.None)).ToNode();

        result["timedOut"]!.GetValue<bool>().ShouldBeFalse();
        var said = result["stdout"]!.GetValue<string>().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        said[0].ShouldNotBe(new FileInfo("/proc/self/fd/0").LinkTarget);
        said[^1].ShouldBe("done");
    }

    [SkippableFact]
    public async Task RunAsync_StderrCaptured()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        var result = (await runner.RunAsync("", "echo oops 1>&2", null, null, null, CancellationToken.None)).ToNode();

        result["stderr"]!.GetValue<string>().ShouldBe("oops\n");
    }

    // Cancelled once the command is running — its shell and the child it started have written their
    // pids, which is state rather than a guess at how long bash takes to start on a busy machine — the
    // call throws and leaves neither process behind. The child runs far longer than any test, so it is
    // only gone because the tree was killed.
    [SkippableFact]
    public async Task RunAsync_CallerCancels_KillsProcessTreeBeforeThrowing()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);
        var pids = Path.Combine(Path.GetTempPath(), $"bash-cancel-{Guid.NewGuid():N}.pids");
        var command = $"sleep 300 & echo \"$$ $!\" > '{pids}.tmp' && mv '{pids}.tmp' '{pids}'; wait";

        using var cts = new CancellationTokenSource();
        var task = runner.RunAsync("", command, timeoutSeconds: 600, null, null, cts.Token);
        await Eventually.Until(() => File.Exists(pids), "the command and its child to be running");
        var running = File.ReadAllText(pids).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(int.Parse).ToList();

        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(task);
        await Eventually.Until(() => running.All(pid => !Directory.Exists($"/proc/{pid}")),
            "the command's shell and its child to be killed");
        File.Delete(pids);
    }

    [SkippableFact]
    public async Task RunAsync_CallerCancels_DoesNotLeakUnobservedReaderExceptions()
    {
        SkipIfNotLinux();
        var runner = new BashRunner(_settings);

        // TaskScheduler.UnobservedTaskException is process-global and xUnit runs collections in
        // parallel, so this handler also fires for faulted tasks abandoned by *other* tests. The
        // forced GC below finalizes those too, so we record only leaks that originate in BashRunner
        // — otherwise an unrelated leak (e.g. a WebChat streaming task) would fail this assertion.
        var leaks = new List<Exception>();
        void handler(object? _, UnobservedTaskExceptionEventArgs e)
        {
            leaks.AddRange(e.Exception.InnerExceptions.Where(IsFromBashRunner));
            e.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            using var cts = new CancellationTokenSource();
            // Continuous output keeps reader tasks pending on ReadAsync at the moment of cancel.
            var task = runner.RunAsync("", "yes hello", timeoutSeconds: 30, null, null, cts.Token);
            await Task.Delay(200);
            cts.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(task);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(50);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }

        leaks.ShouldBeEmpty();
    }

    // Attributes a faulted-task exception to BashRunner by its fully-qualified type name in the
    // stack trace. The full name (not just "BashRunner") avoids matching this test class.
    private static bool IsFromBashRunner(Exception ex) =>
        ex.StackTrace?.Contains(typeof(BashRunner).FullName!, StringComparison.Ordinal) ?? false;

    // A container root that is not "/", so the difference between the runner's own coordinates and
    // the machine's is visible at all.
    // With no launcher there is no mount to put a conversation's workspace at the name everybody
    // uses, so the runner goes to the directory itself: a command and the file tools must still
    // agree on where `workspace` is, and each conversation's must still be its own.
    [SkippableFact]
    public async Task RunAsync_InAWorkspace_RunsInItsConversationsOwnDirectory_AndCallsItHome()
    {
        SkipIfNotLinux();
        using var root = new TempRoot();
        var places = new SandboxDirectories(
            Path.Combine(root.Path, "home"), Path.Combine(root.Path, "workspace"), Path.Combine(root.Path, "workspaces"),
            Path.Combine(root.Path, "tmp"), Path.Combine(root.Path, "tmps"));
        var runner = new BashRunner(root.Options with
        {
            Directories = places,
            Environment = CommandEnvironment.Minimal(places.Workspace, places.Home, _ => null)
        });
        var (one, two) = (CommandSession.TryOf(TestTurns.Of("one"))!, CommandSession.TryOf(TestTurns.Of("two"))!);

        var wrote = (await runner.RunAsync("workspace", "echo mine > note; cd ~ && ls", null, one, null, CancellationToken.None)).ToNode();
        var other = (await runner.RunAsync("workspace", "ls | wc -l", null, two, null, CancellationToken.None)).ToNode();

        wrote["stdout"]!.GetValue<string>().ShouldBe("note\n");
        wrote["cwd"]!.GetValue<string>().ShouldBe("workspace");
        other["stdout"]!.GetValue<string>().Trim().ShouldBe("0");
        File.Exists(Path.Combine(places.Workspaces, one.Workspace.Segment, "note")).ShouldBeTrue();
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bash-root-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public BashRunnerOptions Options => new()
        {
            ContainerRoot = Path,
            DefaultTimeoutSeconds = 2,
            MaxTimeoutSeconds = 3,
            OutputCapBytes = 1024
        };

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch
            {
                // A temp directory that outlives the run is not a test failure.
            }
        }
    }
}