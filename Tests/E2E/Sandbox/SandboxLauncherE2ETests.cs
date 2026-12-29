using System.Text;
using System.Text.Json;
using Domain.Channels;
using Domain.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sandbox;

// What a command can and cannot do, asked of the real image: the root launcher starts the server
// as a uid of its own and runs every command as PUID, with no capabilities, no way to gain any and
// none of the server's environment. Nothing below the image can say this — the in-process runner
// is the test user running bash.
[Trait("Category", "E2E")]
[Collection(SandboxE2ECollection.Name)]
public class SandboxLauncherE2ETests(SandboxE2EFixture fixture)
{
    [SkippableFact]
    public async Task ACommand_RunsAsPuidWithNoCapabilities()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            "id -u; id -g; grep -E '^(CapEff|CapBnd|NoNewPrivs)' /proc/self/status", cts.Token);

        var stdout = Stdout(result);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe(SandboxE2EFixture.Uid.ToString(), stdout);
        lines[1].ShouldBe(SandboxE2EFixture.Gid.ToString(), stdout);
        stdout.ShouldContain("CapEff:\t0000000000000000");
        stdout.ShouldContain("CapBnd:\t0000000000000000");
        stdout.ShouldContain("NoNewPrivs:\t1");
    }

    // Whose command it was reaches the launcher, which is what will keep one conversation's commands
    // from another's: held by the record it leaves in the container's log, one line per exec naming
    // the conversation and how the command ended — and never the command, which may carry what its
    // conversation would not want kept.
    [SkippableFact]
    public async Task ACommand_IsRecordedUnderItsConversation_AndNotByItsText()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var conversation = TestTurns.Of($"7:{Guid.NewGuid():N}");
        var key = ConversationKey.TryOf(conversation)!.Segment;
        await using var client = await fixture.ConnectAsync(cts.Token, conversation);

        Stdout(await ExecAsync(client, "echo said-in-the-command; exit 3", cts.Token)).ShouldBe("said-in-the-command\n");

        var record = await fixture.ExecRecordAsync(key, cts.Token);
        record.ShouldContain($"conversation={key} exit=3 ms=");
        record.ShouldNotContain("said-in-the-command");
    }

    // In the real image, on both of the server's routes: a file tool acts in the server's own
    // process and a command goes through the launcher, and neither serves a call of no conversation.
    [SkippableTheory]
    [InlineData("fs_exec")]
    [InlineData("fs_info")]
    [InlineData("fs_glob")]
    public async Task ACallNamingNoConversation_IsRefusedByName(string tool)
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsNobodyAsync(cts.Token);

        var refused = Parse(await client.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["path"] = "",
            ["basePath"] = "",
            ["pattern"] = "*",
            ["command"] = "true"
        }, cancellationToken: cts.Token));

        refused.GetProperty("errorCode").GetString().ShouldBe("invalid_argument", refused.ToString());
        refused.GetProperty("message").GetString()!.ShouldContain("names no conversation");
    }

    // The bounds compose puts on the container are the ones every command runs under: read where
    // the kernel keeps them, so a stack that starts the image without them reddens here.
    [SkippableFact]
    public async Task ACommand_RunsUnderTheContainersMemoryAndProcessBounds()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            "cat /sys/fs/cgroup/memory.max /sys/fs/cgroup/memory.swap.max /sys/fs/cgroup/pids.max", cts.Token);

        Stdout(result).ShouldBe($"{SandboxContainer.MemoryLimit}\n0\n{SandboxContainer.PidsLimit}\n");
    }

    [SkippableFact]
    public async Task ACommand_SeesNoneOfTheServersEnvironment()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, "env; echo HOME=$HOME", cts.Token);

        var stdout = Stdout(result);
        stdout.ShouldNotContain(SandboxE2EFixture.PlantedSecret);
        stdout.ShouldNotContain(SandboxE2EFixture.PlantedSecretName);
        stdout.ShouldNotContain(McpTestSecret.Value);
        stdout.ShouldContain("HOME=/workspace");
    }

    // The server holds the deployment secret; a command may not read it out of /proc, attach to
    // it, or stop it. It runs as another uid, and since a command lives in its conversation's own
    // session the server is not among the processes it can name at all.
    [SkippableFact]
    public async Task ACommand_CannotReadTraceOrKillTheServer()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, """
            echo "the server's: $(ps -e -o uid= | grep -c -w 1700)"
            cat /proc/[0-9]*/environ 2>/dev/null | tr '\0' '\n' | grep -c MCP__
            kill -9 -1 2>/dev/null
            echo done
            """, cts.Token);
        var after = await ExecAsync(client, "echo still-serving", cts.Token);

        Stdout(result).ShouldStartWith("the server's: 0\n0\n", Case.Sensitive, result.ToString());
        Stdout(after).ShouldBe("still-serving\n", after.ToString());
    }

    // The container holds SYS_ADMIN for FUSE; a command must not get it back, neither by asking
    // for a namespace of its own nor through the one setuid binary that could mount. A user
    // namespace needs no capability to make — Docker's filter allows it once the container holds
    // SYS_ADMIN — and is root inside, which is where most kernel escalations start; on master's
    // container it was refused, and the launcher's own filter keeps it so on every host.
    [SkippableFact]
    public async Task ACommand_CannotUnshareOrMount()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, """
            unshare -m true 2>/dev/null && echo "unshared"
            unshare -Ur true 2>/dev/null && echo "user namespace"
            unshare -Urm sh -c 'mount -t tmpfs none /tmp' 2>/dev/null && echo "mounted in a user namespace"
            [ -u /usr/bin/fusermount3 ] && echo "setuid fusermount3"
            mkdir -p /tmp/m && fusermount3 -o ro /tmp/m 2>/dev/null && echo "mounted"
            echo done
            """, cts.Token);

        var stdout = Stdout(result);
        stdout.ShouldNotContain("unshared");
        stdout.ShouldNotContain("user namespace");
        stdout.ShouldNotContain("setuid fusermount3");
        stdout.ShouldNotContain("mounted");
        stdout.ShouldContain("done");
    }

    // The container holds SYS_ADMIN, which Docker's own filter answers with bpf, perf_event_open,
    // setns and more — enough to read kernel memory and write into the host's processes. Only the
    // launcher and the vfs daemon hold it, so this is what a command would have if it ever ran as
    // one of them: the namespaces the unit makes and joins (a mount namespace of its own, the
    // conversation's pid namespace) and nothing else. Each syscall is called with nonsense, so an
    // allowed one fails EINVAL, EBADF or EFAULT and only the filter answers EPERM — by the number it
    // has on the machine the image was built for, as the launcher's own filter is.
    [SkippableFact]
    public async Task ARootProcessInTheContainer_GetsOnlyTheLaunchersSyscalls()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var output = await fixture.ExecAsRootAsync("""
            python3 -c "
            import ctypes, os, platform
            libc = ctypes.CDLL(None, use_errno=True)
            numbers = {'x86_64': (321, 298, 308), 'aarch64': (280, 241, 268)}[platform.machine()]
            for name, nr in zip(('bpf', 'perf_event_open', 'setns'), numbers):
                libc.syscall(nr, 0, 0, 0, 0, 0)
                print(name, os.strerror(ctypes.get_errno()))
            # Joining is for a pid namespace alone: the same call naming any other kind is refused,
            # and the one it allows gets as far as the descriptor, which here is no namespace.
            for kind, flag in (('mount', 0x00020000), ('network', 0x40000000), ('pid', 0x20000000)):
                libc.syscall(numbers[2], -1, flag, 0, 0, 0)
                print('setns', kind, os.strerror(ctypes.get_errno()))
            "
            unshare -U true 2>/dev/null && echo "user namespace"
            unshare -n true 2>/dev/null && echo "network namespace"
            unshare -m true && echo "mount namespace"
            unshare -pf true && echo "pid namespace"
            """, cts.Token);

        output.ShouldContain("bpf Operation not permitted");
        output.ShouldContain("perf_event_open Operation not permitted");
        output.ShouldContain("setns Operation not permitted");
        output.ShouldContain("setns mount Operation not permitted");
        output.ShouldContain("setns network Operation not permitted");
        output.ShouldContain("setns pid Bad file descriptor");
        output.ShouldNotContain("user namespace");
        output.ShouldNotContain("network namespace");
        output.ShouldContain("mount namespace");
        output.ShouldContain("pid namespace");
    }

    // The filter answers clone3 ENOSYS, because its flags sit behind a pointer a filter cannot
    // read; glibc then falls back to clone, whose flags it can. Threads and process spawning are
    // what that fallback carries, so both must still work.
    [SkippableFact]
    public async Task ACommand_StillMakesThreadsAndProcesses()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, """
            python3 -c "
            import subprocess, threading
            out = []
            t = threading.Thread(target=lambda: out.append(subprocess.run(['echo', 'spawned'], capture_output=True, text=True).stdout.strip()))
            t.start(); t.join()
            print('thread', out[0])
            "
            """, cts.Token);

        Stdout(result).ShouldContain("thread spawned");
    }

    [SkippableFact]
    public async Task ATimeout_KillsTheWholeTree()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var timedOut = await ExecAsync(client, "(sleep 377 &) ; sleep 378", cts.Token, timeoutSeconds: 2);
        var after = await ExecAsync(client, "pgrep -f 'sleep 37[78]' || echo none", cts.Token);

        timedOut.GetProperty("timedOut").GetBoolean().ShouldBeTrue(timedOut.ToString());
        timedOut.GetProperty("exitCode").GetInt32().ShouldBe(-1);
        Stdout(after).Trim().ShouldBe("none");
    }

    [SkippableFact]
    public async Task AnExitCodeIsData_AndAFloodKeepsItsStartAndItsEnd()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var failed = await ExecAsync(client, "echo out; echo err >&2; exit 7", cts.Token);
        var flood = await ExecAsync(client, "echo first; head -c 200000 /dev/zero | tr '\\0' 'x'; echo last", cts.Token);

        failed.GetProperty("exitCode").GetInt32().ShouldBe(7);
        Stdout(failed).ShouldBe("out\n");
        failed.GetProperty("stderr").GetString().ShouldBe("err\n");
        flood.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        // 6 + 200000 + 5 bytes written, 65536 of them kept.
        Stdout(flood).ShouldStartWith("first\nx");
        Stdout(flood).ShouldContain("x\n[134475 bytes left out here]\nx");
        Stdout(flood).ShouldEndWith("xlast\n");
    }

    // The file tools run inside the server, as its own uid; commands run as PUID. Both have to be
    // able to change what the other made, or a note the agent wrote is one a script cannot edit.
    [SkippableFact]
    public async Task AFileTheToolWrote_ACommandCanEditAndMakeExecutable()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var name = $"tool-{Guid.NewGuid():N}.sh";

        var created = await client.CallToolAsync("fs_create", new Dictionary<string, object?>
        {
            ["path"] = $"workspace/{name}",
            ["content"] = "echo before\n",
            ["overwrite"] = false,
            ["createDirectories"] = true
        }, cancellationToken: cts.Token);
        var edited = await ExecAsync(client,
            $"cd ~ && sed -i 's/before/after/' {name} && chmod +x {name} && ./{name}", cts.Token);

        Parse(created).TryGetProperty("ok", out var ok).ShouldBeFalse(Parse(created).ToString());
        edited.GetProperty("exitCode").GetInt32().ShouldBe(0, edited.ToString());
        Stdout(edited).ShouldBe("after\n");
    }

    [SkippableFact]
    public async Task AFileACommandWrote_TheToolCanEdit()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var name = $"command-{Guid.NewGuid():N}.md";

        await ExecAsync(client, $"mkdir -p ~/made && echo before > ~/made/{name}", cts.Token);
        var edited = await client.CallToolAsync("fs_edit", new Dictionary<string, object?>
        {
            ["path"] = $"workspace/made/{name}",
            ["edits"] = new[] { new Dictionary<string, object?> { ["oldString"] = "before", ["newString"] = "after" } }
        }, cancellationToken: cts.Token);
        var read = await ExecAsync(client, $"cat ~/made/{name}", cts.Token);

        Parse(edited).TryGetProperty("ok", out var ok).ShouldBeFalse(Parse(edited).ToString());
        Stdout(read).ShouldBe("after\n");
    }

    // What a command copies or unpacks keeps the mode it came with, 0644 as a mount gives every file, and the server is
    // another user: it may not write into such a file, though in that directory it may put another in its place.
    [SkippableFact]
    public async Task ACommandsFileThatOnlyItsOwnerMayWrite_IsEdited_AndStaysTheCommands()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var name = $"unpacked-{Guid.NewGuid():N}.sh";
        await ExecAsync(client, $"echo before > ~/{name} && chmod 744 ~/{name}", cts.Token);

        var edited = await EditAsync(client, name, cts.Token);
        var after = await ExecAsync(client, $"cat ~/{name}; stat -c '%U %a' ~/{name}; id -un; echo more >> ~/{name} && echo written", cts.Token);

        Parse(edited).TryGetProperty("ok", out _).ShouldBeFalse(Parse(edited).ToString());
        var said = Stdout(after).TrimEnd().Split('\n');
        said[0].ShouldBe("after");
        said[1].ShouldBe($"{said[2]} 774");
        said[3].ShouldBe("written");
    }

    [SkippableFact]
    public async Task ACommandsFileMarkedReadOnly_IsNotEdited()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var name = $"read-only-{Guid.NewGuid():N}.md";
        await ExecAsync(client, $"echo before > ~/{name} && chmod 444 ~/{name}", cts.Token);

        var edited = Parse(await EditAsync(client, name, cts.Token));

        edited.GetProperty("errorCode").GetString().ShouldBe(ToolError.Codes.PermissionDenied, edited.ToString());
        Stdout(await ExecAsync(client, $"cat ~/{name}", cts.Token)).ShouldBe("before\n");
    }

    // A script that ends in chmod 600, or makes its file with mkstemp: the server is another user and cannot read it, and
    // what it answers is all that tells the agent why, and what to do.
    [SkippableFact]
    public async Task ACommandsFileKeptToItsUser_IsRefusedWithWhatOpensIt_AndThenRead()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var name = $"kept-{Guid.NewGuid():N}";
        await ExecAsync(client, $"mkdir -m 700 ~/{name} && echo before > ~/{name}/file && chmod 600 ~/{name}/file", cts.Token);

        var inside = Parse(await ReadBytesAsync(client, $"{name}/file", cts.Token));
        await ExecAsync(client, $"chmod g+rx ~/{name}", cts.Token);
        var file = Parse(await ReadBytesAsync(client, $"{name}/file", cts.Token));
        await ExecAsync(client, $"chmod g+r ~/{name}/file", cts.Token);
        var read = Parse(await ReadBytesAsync(client, $"{name}/file", cts.Token));

        foreach (var (refused, opens) in new[] { (inside, "(700)"), (file, "(600)") })
        {
            refused.GetProperty("errorCode").GetString().ShouldBe(ToolError.Codes.PermissionDenied, refused.ToString());
            refused.GetProperty("hint").GetString().ShouldNotBeNull().ShouldContain(opens);
        }

        Encoding.UTF8.GetString(read.GetProperty("contentBase64").GetBytesFromBase64()).ShouldBe("before\n");
    }

    private static async Task<CallToolResult> ReadBytesAsync(McpClient client, string name, CancellationToken ct) =>
        await client.CallToolAsync("fs_blob_read", new Dictionary<string, object?>
        {
            ["path"] = $"workspace/{name}",
            ["offset"] = 0,
            ["length"] = 1024
        }, cancellationToken: ct);

    private static async Task<CallToolResult> EditAsync(McpClient client, string name, CancellationToken ct) =>
        await client.CallToolAsync("fs_edit", new Dictionary<string, object?>
        {
            ["path"] = $"workspace/{name}",
            ["edits"] = new[] { new Dictionary<string, object?> { ["oldString"] = "before", ["newString"] = "after" } }
        }, cancellationToken: ct);

    // A command still running goes on with a file copied over the one it opened: whose it is and who may write it are as
    // they were at once, and not from the next command on.
    [SkippableFact]
    public async Task AFileCopiedOverACommandsOwn_StaysTheCommands()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var name = $"command-{Guid.NewGuid():N}.bin";
        var stat = $"stat -c '%u %g %a' /home/sandbox_user/{name}";
        await ExecAsync(client, $"echo before > /home/sandbox_user/{name} && chmod 660 /home/sandbox_user/{name}", cts.Token);
        var before = await fixture.ExecAsRootAsync(stat, cts.Token);

        foreach (var (text, offset, last) in new[] { ("one ", 0, false), ("two", 4, true) })
        {
            var written = await client.CallToolAsync("fs_blob_write", new Dictionary<string, object?>
            {
                ["path"] = $"home/sandbox_user/{name}",
                ["contentBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
                ["offset"] = offset,
                ["overwrite"] = true,
                ["transfer"] = "one",
                ["last"] = last
            }, cancellationToken: cts.Token);
            Parse(written).TryGetProperty("ok", out _).ShouldBeFalse(Parse(written).ToString());
        }

        (await fixture.ExecAsRootAsync(stat, cts.Token)).ShouldBe(before);
        (await fixture.ExecAsRootAsync($"cat /home/sandbox_user/{name}", cts.Token)).Trim().ShouldBe("one two");
        (await fixture.ExecAsRootAsync("find /workspaces/.ziggurat-arriving -type f", cts.Token)).Trim().ShouldBeEmpty();
    }

    private static string Stdout(JsonElement result) =>
        result.TryGetProperty("stdout", out var stdout) ? stdout.GetString()! : result.ToString();

    private static async Task<JsonElement> ExecAsync(
        McpClient client, string command, CancellationToken ct, int? timeoutSeconds = null)
    {
        var result = await client.CallToolAsync("fs_exec", new Dictionary<string, object?>
        {
            ["path"] = "",
            ["command"] = command,
            ["timeoutSeconds"] = timeoutSeconds
        }, cancellationToken: ct);

        return Parse(result);
    }

    private static JsonElement Parse(CallToolResult result) =>
        JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
}