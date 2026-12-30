using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Channels;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Infrastructure.Clients.Bash;
using Shouldly;
using Xunit;

namespace Tests.Unit.Infrastructure;

// The server's half of the launcher protocol, against a launcher played by the test: one request
// line in, one answer line out. The launcher itself (sandbox-runtime/) is exercised in the real
// image by the sandbox E2E suite.
public class LauncherRunnerTests : IDisposable
{
    private readonly string _socket = Path.Combine(Path.GetTempPath(), $"launcher-{Guid.NewGuid():N}.sock");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"launcher-root-{Guid.NewGuid():N}");
    private static readonly CommandSession _conversation =
        new(ConversationKey.TryOf("jonas", "sched-9-1")!, ConversationKey.TryOf("jonas", "7:42")!);
    private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LauncherRunnerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "work"));
    }

    private LauncherRunner Runner(IReadOnlyDictionary<string, string>? environment = null, string? bridgeUrl = null) => new(
        new BashRunnerOptions
        {
            ContainerRoot = _root,
            DefaultTimeoutSeconds = 7,
            MaxTimeoutSeconds = 30,
            OutputCapBytes = 512,
            Environment = environment ?? new Dictionary<string, string> { ["HOME"] = "/home/sandbox_user" }
        },
        _socket,
        bridgeUrl);

    private static void SkipIfNotLinux() =>
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Linux), "Unix sockets as the launcher uses them");

    // Accepts one connection, records the request line and answers with `answer` (null: hang up).
    private Task<string> PlayLauncherAsync(string? answer, TaskCompletionSource? hungUp = null)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_socket));
        listener.Listen(1);
        return Task.Run(async () =>
        {
            using (listener)
            using (var connection = await listener.AcceptAsync())
            await using (var stream = new NetworkStream(connection))
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var request = await reader.ReadLineAsync() ?? "";
                _requested.TrySetResult();
                if (answer is not null)
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"));
                }
                else if (hungUp is not null)
                {
                    // Waits for the runner to close its end, which is what a cancellation is.
                    var buffer = new byte[1];
                    var read = await stream.ReadAsync(buffer);
                    if (read == 0)
                    {
                        hungUp.TrySetResult();
                    }
                }

                return request;
            }
        });
    }

    [SkippableFact]
    public async Task RunAsync_SendsTheJailedCwdTheClampedTimeoutTheCapAndTheEnvironment()
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync(
            """{"stdout":"hi\n","stderr":"","exitCode":0,"timedOut":false,"truncated":false,"durationMs":4}""");

        await Runner().RunAsync("/work", "echo hi", 999, _conversation, null, CancellationToken.None);

        var request = JsonNode.Parse(await launcher)!;
        request["command"]!.GetValue<string>().ShouldBe("echo hi");
        request["cwd"]!.GetValue<string>().ShouldBe(Path.Combine(_root, "work"));
        request["timeoutSeconds"]!.GetValue<int>().ShouldBe(30);
        request["outputCapBytes"]!.GetValue<int>().ShouldBe(512);
        request["env"]!["HOME"]!.GetValue<string>().ShouldBe("/home/sandbox_user");
        request["do"]!.GetValue<string>().ShouldBe("exec");
        request["conversation"]!.GetValue<string>().ShouldBe("jonas.sched-9-1");
        request["workspace"]!.GetValue<string>().ShouldBe("jonas.7_003a42");
    }

    // What the sandbox keeps of each conversation is the launcher's to list and to drop: the names
    // come back as keys, and one no conversation spells is nobody's to sweep.
    [SkippableFact]
    public async Task ListAsync_AsksTheLauncher_AndReadsOnlyWhatAConversationSpells()
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync("""{"conversations":["jonas.7_003a42","lost+found","jonas.sched-9-1"]}""");

        var kept = await Runner().ListAsync(CancellationToken.None);

        JsonNode.Parse(await launcher)!.ToJsonString().ShouldBe("""{"do":"list"}""");
        kept.Select(k => k.Conversation.Conversation).ShouldBe(
            [new ConversationRef("jonas", "7:42"), new ConversationRef("jonas", "sched-9-1")]);
    }

    [SkippableFact]
    public async Task DropAsync_NamesTheConversation_AndALauncherThatCouldNotIsAFailure()
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync("""{"error":"cannot drop the conversation: busy"}""");

        var failed = await Should.ThrowAsync<IOException>(
            () => Runner().DropAsync(ConversationKey.TryOf("jonas", "7:42")!, null, CancellationToken.None));

        JsonNode.Parse(await launcher)!.ToJsonString().ShouldBe("""{"do":"drop","conversation":"jonas.7_003a42"}""");
        failed.Message.ShouldContain("busy");
    }

    // The launcher keeps each conversation's commands apart, so a command of no conversation is not
    // one it can place: refused here, by name, before the launcher is asked at all.
    [SkippableFact]
    public async Task RunAsync_ForNoConversation_IsRefusedWithoutAskingTheLauncher()
    {
        SkipIfNotLinux();

        var result = (await Runner().RunAsync("", "true", null, null, null, CancellationToken.None)).ToNode();

        result["ok"]!.GetValue<bool>().ShouldBeFalse();
        result["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");
        result["message"]!.GetValue<string>().ShouldContain("names no conversation");
    }

    // The token goes to the launcher, which hands it to the call's daemon and to nothing the
    // command can read — and only where the sandbox knows where the bridge is.
    [SkippableFact]
    public async Task RunAsync_WithACallToken_AsksTheLauncherToServeTheMountsThroughTheBridge()
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync(
            """{"stdout":"","stderr":"","exitCode":0,"timedOut":false,"truncated":false,"durationMs":1}""");

        await Runner(bridgeUrl: "http://agent:8080/api/vfs-bridge")
            .RunAsync("", "ls /vault", null, _conversation, new VfsBridgeGrant("tok-1", ["timers", "vault"]), CancellationToken.None);

        var bridge = JsonNode.Parse(await launcher)!["bridge"]!;
        bridge["url"]!.GetValue<string>().ShouldBe("http://agent:8080/api/vfs-bridge");
        bridge["token"]!.GetValue<string>().ShouldBe("tok-1");
        bridge["served"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["timers", "vault"]);
    }

    [SkippableTheory]
    [InlineData(null, "tok-1")]
    [InlineData("http://agent:8080/api/vfs-bridge", null)]
    public async Task RunAsync_WithoutBothATokenAndABridge_ServesNoMounts(string? bridgeUrl, string? token)
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync(
            """{"stdout":"","stderr":"","exitCode":0,"timedOut":false,"truncated":false,"durationMs":1}""");

        await Runner(bridgeUrl: bridgeUrl).RunAsync(
            "", "ls", null, _conversation, token is null ? null : new VfsBridgeGrant(token), CancellationToken.None);

        JsonNode.Parse(await launcher)!["bridge"].ShouldBeNull();
    }

    [SkippableFact]
    public async Task RunAsync_NoTimeout_SendsTheDefault()
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync(
            """{"stdout":"","stderr":"","exitCode":0,"timedOut":false,"truncated":false,"durationMs":1}""");

        await Runner().RunAsync("", "true", null, _conversation, null, CancellationToken.None);

        JsonNode.Parse(await launcher)!["timeoutSeconds"]!.GetValue<int>().ShouldBe(7);
    }

    [SkippableFact]
    public async Task RunAsync_TheAnswer_IsTheExecResultWithACwdRelativeToTheRoot()
    {
        SkipIfNotLinux();
        _ = PlayLauncherAsync(
            """{"stdout":"out","stderr":"err","exitCode":3,"timedOut":false,"truncated":true,"durationMs":12}""");

        var result = (await Runner().RunAsync("work", "x", null, _conversation, null, CancellationToken.None)).ToNode();

        result["stdout"]!.GetValue<string>().ShouldBe("out");
        result["stderr"]!.GetValue<string>().ShouldBe("err");
        result["exitCode"]!.GetValue<int>().ShouldBe(3);
        result["truncated"]!.GetValue<bool>().ShouldBeTrue();
        result["durationMs"]!.GetValue<long>().ShouldBe(12);
        result["cwd"]!.GetValue<string>().ShouldBe("work");
    }

    [SkippableFact]
    public async Task RunAsync_ATimeout_IsReportedAsBefore()
    {
        SkipIfNotLinux();
        _ = PlayLauncherAsync(
            """{"stdout":"","stderr":"","exitCode":-1,"timedOut":true,"truncated":false,"durationMs":1000}""");

        var result = (await Runner().RunAsync("", "sleep 9", 1, _conversation, null, CancellationToken.None)).ToNode();

        result["timedOut"]!.GetValue<bool>().ShouldBeTrue();
        result["exitCode"]!.GetValue<int>().ShouldBe(-1);
    }

    [SkippableFact]
    public async Task RunAsync_ALauncherThatCouldNotRunIt_IsAnErrorEnvelope()
    {
        SkipIfNotLinux();
        _ = PlayLauncherAsync("""{"error":"cannot isolate the command: Operation not permitted"}""");

        var result = (await Runner().RunAsync("", "true", null, _conversation, null, CancellationToken.None)).ToNode();

        result["ok"]!.GetValue<bool>().ShouldBeFalse();
        result["message"]!.GetValue<string>().ShouldContain("cannot isolate the command");
    }

    // The working directory exists, or not, inside the command's own namespace — a mount under /vfs
    // is only there — so the launcher is the one to say it is missing.
    [SkippableFact]
    public async Task RunAsync_ADirectoryOnlyTheLauncherCanSee_IsAskedAndItsAbsenceIsNotFound()
    {
        SkipIfNotLinux();
        var launcher = PlayLauncherAsync("""{"error":"no such working directory","code":"not_found"}""");

        var result = (await Runner().RunAsync("vfs/timers", "ls", null, _conversation, null, CancellationToken.None)).ToNode();

        JsonNode.Parse(await launcher)!["cwd"]!.GetValue<string>().ShouldBe(Path.Combine(_root, "vfs", "timers"));
        result["errorCode"]!.GetValue<string>().ShouldBe("not_found");
        result["message"]!.GetValue<string>().ShouldContain("does not exist");
    }

    // Hanging up is the cancellation: the launcher kills the tree when its connection closes.
    [SkippableFact]
    public async Task RunAsync_Cancelled_HangsUpOnTheLauncher()
    {
        SkipIfNotLinux();
        var hungUp = new TaskCompletionSource();
        _ = PlayLauncherAsync(null, hungUp);
        using var cts = new CancellationTokenSource();

        var run = Runner().RunAsync("", "sleep 60", null, _conversation, null, cts.Token);
        await _requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(run);
        await hungUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // What the file tools wrote is handed to the command's user by the launcher before the command
    // runs — only those paths, not the whole home volume, which on prod is a walk of 172k entries
    // before every command. Each path goes once: the next command has nothing new to adopt.
    [SkippableFact]
    public async Task RunAsync_SendsWhatTheFileToolsWroteOnce()
    {
        SkipIfNotLinux();
        const string answer = """{"stdout":"","stderr":"","exitCode":0,"timedOut":false,"truncated":false,"durationMs":1}""";
        var runner = Runner();
        runner.Wrote("/home/sandbox_user/a.py");
        runner.Wrote("/home/sandbox_user/dir");
        runner.Wrote("/home/sandbox_user/a.py");

        var first = PlayLauncherAsync(answer);
        await runner.RunAsync("", "true", null, _conversation, null, CancellationToken.None);
        var adopted = JsonNode.Parse(await first)!["adopt"]!.AsArray().Select(n => n!.GetValue<string>()).Order();

        File.Delete(_socket);
        var second = PlayLauncherAsync(answer);
        await runner.RunAsync("", "true", null, _conversation, null, CancellationToken.None);

        adopted.ShouldBe(["/home/sandbox_user/a.py", "/home/sandbox_user/dir"]);
        JsonNode.Parse(await second)!["adopt"].ShouldBeNull();
    }

    // A command that never reached the launcher adopted nothing, so what it carried waits for the
    // next one rather than staying the server's for good.
    [SkippableFact]
    public async Task RunAsync_ALauncherNeverReached_KeepsWhatItCarriedForTheNext()
    {
        SkipIfNotLinux();
        var runner = Runner();
        runner.Wrote("/home/sandbox_user/a.py");

        await Should.ThrowAsync<SocketException>(() => runner.RunAsync("", "true", null, _conversation, null, CancellationToken.None));

        var launcher = PlayLauncherAsync(
            """{"stdout":"","stderr":"","exitCode":0,"timedOut":false,"truncated":false,"durationMs":1}""");
        await runner.RunAsync("", "true", null, _conversation, null, CancellationToken.None);
        JsonNode.Parse(await launcher)!["adopt"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(["/home/sandbox_user/a.py"]);
    }

    [SkippableFact]
    public async Task RunAsync_PathClimbingOutOfTheRoot_IsRefusedWithoutAskingTheLauncher()
    {
        SkipIfNotLinux();

        var result = (await Runner().RunAsync("../../etc", "pwd", null, _conversation, null, CancellationToken.None)).ToNode();

        result["ok"]!.GetValue<bool>().ShouldBeFalse();
        result["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");
    }

    public void Dispose()
    {
        try
        {
            File.Delete(_socket);
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // A leftover temp entry is not a failing test.
        }
    }
}