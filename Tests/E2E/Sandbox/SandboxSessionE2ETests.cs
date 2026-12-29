using System.Text.Json;
using Domain.Channels;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sandbox;

// A conversation's session as the image really makes it: every command of one conversation runs in
// one pid namespace, which it shares with that conversation's other commands and with nobody
// else's. Only here are the namespace, the container's syscall filter that allows making and
// joining it, and the two uids real.
[Trait("Category", "E2E")]
[Collection(SandboxE2ECollection.Name)]
public class SandboxSessionE2ETests(SandboxE2EFixture fixture)
{
    private readonly ConversationContext _one = TestTurns.Of($"ses-one-{Guid.NewGuid():N}");
    private readonly ConversationContext _two = TestTurns.Of($"ses-two-{Guid.NewGuid():N}");

    private static string Key(ConversationContext conversation) => ConversationKey.TryOf(conversation)!.Segment;

    // What a command left running is still its conversation's to find and stop, calls later: the
    // session outlives the exec that started it for as long as anything runs in it.
    [SkippableFact]
    public async Task ALaterCommand_SeesAndStopsWhatAnEarlierOneOfItsConversationLeftRunning()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);

        var started = await ExecAsync(one, "nohup sleep 300 >/dev/null 2>&1 & echo $!", cts.Token);
        var pid = Stdout(started).Trim();
        var stopped = await ExecAsync(one,
            // The job is the shell's fork until it has become what it was asked to run.
            $"until [ \"$(ps -o comm= -p {pid})\" = sleep ]; do sleep 0.05; done; "
            // Gone once it is, not a while after the kill: a busy machine takes longer to end it than any while.
            + $"ps -o args= -p {pid}; kill {pid} && echo stopped; "
            + $"for i in $(seq 600); do ps -p {pid} >/dev/null || break; sleep 0.05; done; ps -p {pid} >/dev/null || echo gone", cts.Token);

        Stdout(stopped).ShouldBe("sleep 300\nstopped\ngone\n", stopped.ToString());
    }

    // A session is its processes and nothing kept: once the last of them is gone the holder goes
    // too, so a conversation that ran one command long ago costs the container no process.
    [SkippableFact]
    public async Task ASession_EndsOnceNothingRunsInIt_AndTheNextCommandStartsAnother()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        var held = $"/run/sandbox/sessions/{Key(_one)}.held";
        await ExecAsync(one, "true", cts.Token);

        await Eventually.Until(
            async () => (await fixture.ExecAsRootAsync($"kill -0 $(cat {held}) 2>/dev/null || echo ended", cts.Token)).Contains("ended"),
            "the idle session's holder exits");
        // Its parent was a unit that is long gone: the container's init collects it, or every
        // session that ever ended would stay in the process table.
        await Eventually.Until(
            async () => (await fixture.ExecAsRootAsync("ps -e -o stat=,args= | grep -c '^Z.*sandbox-launcher'", cts.Token)).Trim() == "0",
            "the ended holder is reaped");
        var again = await ExecAsync(one, "echo $$ is not 1; ps -o args= -p 1", cts.Token);

        Stdout(again).ShouldEndWith("sandbox-launcher session " + held + $" /run/sandbox/sessions/{Key(_one)}.join\n");
    }

    // Execs of one conversation arrive together (parallel tools, subagents) and one after another
    // with nothing in between, so the first of a round starts a session while the others join it,
    // and the next round lands as the last one's holder is leaving. None may be turned away.
    [SkippableFact]
    public async Task ExecsArrivingTogetherAndBackToBack_AllEnterTheirConversationsSession()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);

        var rounds = new List<JsonElement[]>();
        foreach (var _ in Enumerable.Range(0, 20))
        {
            rounds.Add(await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ExecAsync(one, "true", cts.Token))));
        }

        rounds.SelectMany(round => round).Select(result => result.ToString())
            .ShouldAllBe(result => result.Contains("\"exitCode\":0"));
    }

    // The gap the workspace left: every command runs as one user, so a running command of another
    // conversation was reachable through /proc/<pid>/cwd. Now its processes are not there at all,
    // by any pid, to look at or to signal.
    [SkippableFact]
    public async Task AnotherConversationsProcesses_AreNotThere()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);
        // Waited for by its own name: started in the background it is still the shell that forked it, by any
        // name, until it has become the sleep, and the count below was once taken before that.
        await ExecAsync(one, """
            echo theirs > ~/secret.md; cd ~; nohup sleep 300 >/dev/null 2>&1 &
            for i in $(seq 600); do pgrep -x sleep >/dev/null && break; sleep 0.05; done
            """, cts.Token);

        var mine = await ExecAsync(one, "pgrep -x sleep | wc -l", cts.Token);
        var theirs = await ExecAsync(two, """
            pgrep -x sleep | wc -l
            cat /proc/[0-9]*/cwd/secret.md 2>/dev/null; echo "read: $?"
            pkill -x sleep; echo "killed: $?"
            ps -e -o user= | sort -u | tr '\n' ' '
            """, cts.Token);
        var still = await ExecAsync(one, "pgrep -x sleep | wc -l; pkill -x sleep", cts.Token);

        Stdout(mine).ShouldBe("1\n", mine.ToString());
        // Its own session holds the holder, the unit, the shell and what the shell runs: no sleep,
        // nobody's file, nothing to kill (pkill's 1 is "no process matched").
        Stdout(theirs).ShouldStartWith("0\nread: 1\nkilled: 1\n", Case.Sensitive, theirs.ToString());
        Stdout(still).ShouldBe("1\n", still.ToString());
    }

    // The session's own /proc is a fresh mount, without the masks Docker lays on the container's:
    // what the command user can do there is what the files' own modes allow.
    [SkippableFact]
    public async Task TheSessionsProc_GivesTheCommandUserNothingTheContainersWithheld()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);

        var result = await ExecAsync(one, """
            echo 1 > /proc/sys/kernel/panic 2>/dev/null && echo "wrote sysctl"
            echo h > /proc/sysrq-trigger 2>/dev/null && echo "wrote sysrq"
            head -c1 /proc/kcore >/dev/null 2>&1 && echo "read kcore"
            head -c1 /proc/1/environ >/dev/null 2>&1 && echo "read the holder's environment"
            ls /proc/1/cwd/ >/dev/null 2>&1 && echo "entered the holder's directory"
            ls /proc/1/root/ >/dev/null 2>&1 && echo "entered the holder's root"
            kill -9 1 2>/dev/null; sleep 0.2; [ -d /proc/1 ] && echo "holder lives"
            echo "pid 1: $(ps -o user=,args= -p 1)"
            """, cts.Token);

        var stdout = Stdout(result);
        stdout.ShouldNotContain("wrote");
        stdout.ShouldNotContain("read ");
        stdout.ShouldNotContain("entered");
        stdout.ShouldContain("holder lives");
        stdout.ShouldContain("sandbox-launcher session");
    }

    // A timeout ends the exec that ran out and everything it started, however it was detached, and
    // nothing of a sibling exec of the same conversation: they share a session, not a fate.
    [SkippableFact]
    public async Task ATimeout_KillsItsOwnExecsProcesses_AndNotASiblingsInTheSameSession()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        // The sibling runs until it is told the other's timeout is over, rather than for a while longer
        // than one: its conversation's /tmp is where a later command of it leaves the word.
        var sibling = ExecAsync(one, "until [ -e /tmp/timeout-over ]; do sleep 0.2; done; echo sibling-finished", cts.Token);

        var timedOut = await ExecAsync(one, "(setsid sleep 301 &) ; sleep 60", cts.Token, timeoutSeconds: 2);
        var left = await ExecAsync(one, "ps -e -o args= | grep -c '^sleep 301'", cts.Token);
        await ExecAsync(one, "touch /tmp/timeout-over", cts.Token);

        timedOut.GetProperty("timedOut").GetBoolean().ShouldBeTrue(timedOut.ToString());
        Stdout(left).ShouldBe("0\n", left.ToString());
        Stdout(await sibling).ShouldBe("sibling-finished\n");
    }

    // /tmp is where a command leaves what it made: the next command of its conversation finds it
    // there, the conversation's file tools read it under the same name, and no other conversation's
    // command or file tool does. The command user owns it, so anything that insists on that works.
    [SkippableFact]
    public async Task Tmp_CarriesBetweenOneConversationsCommandsAndFileTools_AndToNobodyElses()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);

        var wrote = await ExecAsync(one, "echo made > /tmp/chart.md; stat -c '%u:%a' /tmp; mktemp >/dev/null && echo mktemp", cts.Token);
        var later = await ExecAsync(one, "cat /tmp/chart.md", cts.Token);
        var byTool = await CallAsync(one, "fs_read", new() { ["path"] = "tmp/chart.md" }, cts.Token);
        var created = await CallAsync(one, "fs_create", new()
        {
            ["path"] = "tmp/from-tool.md", ["content"] = "tool\n", ["overwrite"] = false, ["createDirectories"] = true
        }, cts.Token);
        var seen = await ExecAsync(one, "cat /tmp/from-tool.md && rm /tmp/from-tool.md && echo removed", cts.Token);
        var others = await ExecAsync(two, "ls -A /tmp | wc -l; ls /run/sandbox/tmp 2>&1 | grep -c denied", cts.Token);
        var othersTool = await CallAsync(two, "fs_info", new() { ["path"] = "tmp/chart.md" }, cts.Token);

        Stdout(wrote).ShouldBe($"{SandboxE2EFixture.Uid}:2770\nmktemp\n", wrote.ToString());
        Stdout(later).ShouldBe("made\n", later.ToString());
        byTool.GetProperty("content").GetString()!.ShouldContain("made");
        created.GetProperty("filePath").GetString().ShouldBe("tmp/from-tool.md");
        Stdout(seen).ShouldBe("tool\nremoved\n", seen.ToString());
        Stdout(others).ShouldBe("0\n1\n", others.ToString());
        othersTool.GetProperty("exists").GetBoolean().ShouldBeFalse();
    }

    // One conversation that runs away must not take the others' commands or the server with it: each
    // has a cgroup of its own with half of what the container has, and the server sits in neither.
    [SkippableFact]
    public async Task AConversation_IsBoundToHalfOfWhatTheSandboxHas_ApartFromTheOthersAndTheServer()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);

        var mine = await ExecAsync(one, "cat /proc/self/cgroup; nohup sleep 300 >/dev/null 2>&1 &", cts.Token);
        var theirs = await ExecAsync(two, "cat /proc/self/cgroup; ls /sys/fs/cgroup/conversations 2>&1 | grep -c denied", cts.Token);
        var bounds = await fixture.ExecAsRootAsync(
            $"cd /sys/fs/cgroup/conversations/{Key(_one)} && cat memory.max pids.max && grep -c . cgroup.procs; "
            + "grep -c . /sys/fs/cgroup/cgroup.procs; pgrep -x dotnet | grep -cxFf - /sys/fs/cgroup/base/cgroup.procs",
            cts.Token);

        Stdout(mine).ShouldBe($"0::/conversations/{Key(_one)}\n", mine.ToString());
        Stdout(theirs).ShouldBe($"0::/conversations/{Key(_two)}\n1\n", theirs.ToString());
        // Its bounds; the holder and the job it kept; nothing in the root; the server in the base.
        bounds.ShouldBe($"{SandboxContainer.MemoryLimit / 2}\n{SandboxContainer.PidsLimit / 2}\n2\n0\n1\n");
    }

    // At its bound a conversation can start nothing, the command that would stop its jobs included:
    // left so, it could never be used again. The next command ends what it runs and says so, the
    // one after works, and nobody else's command noticed any of it.
    [SkippableFact]
    public async Task AConversationAtItsBoundOfProcesses_IsEndedByItsNextCommand_AndCostsNobodyElse()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);
        const string fill = """
            python3 -c "
            import subprocess
            try:
                while True: subprocess.Popen(['sleep', '600'], start_new_session=True, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            except OSError: print('full')
            "
            """;

        var filled = await ExecAsync(one, fill, cts.Token, timeoutSeconds: 120);
        var elsewhere = await ExecAsync(two, "sleep 0.1 & wait; echo fine", cts.Token);
        var refused = await ExecAsync(one, "echo never", cts.Token);
        var again = await ExecAsync(one, "pgrep -c sleep; echo room", cts.Token);

        Stdout(filled).ShouldBe("full\n", filled.ToString());
        Stdout(elsewhere).ShouldBe("fine\n", elsewhere.ToString());
        refused.ToString().ShouldContain("Everything it was running has been stopped", customMessage: refused.ToString());
        Stdout(again).ShouldBe("0\nroom\n", again.ToString());
    }

    // A conversation that is gone leaves nothing behind: the agent's sweep asks what is kept and
    // drops it, which ends whatever still ran for it and removes its workspace and its /tmp. The
    // same conversation, were it to speak again, starts from nothing.
    [SkippableFact]
    public async Task ADroppedConversation_LeavesNoProcessNoWorkspaceAndNoTmp()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);
        await ExecAsync(one, "echo kept > ~/note.md; echo made > /tmp/chart.md; nohup sleep 300 >/dev/null 2>&1 &", cts.Token);
        await ExecAsync(two, "echo theirs > ~/note.md", cts.Token);
        var conversation = new Dictionary<string, object?> { ["agentId"] = _one.AgentId, ["conversationId"] = _one.ConversationId };

        // The sweep is the agent's own, signed for nobody and part of no conversation; the same
        // call made as part of one, as a turn's or a built app's page's would be, is refused.
        await using var sweep = await fixture.ConnectAsNobodyAsync(cts.Token);
        var inAConversation = await TextAsync(two, ChannelProtocol.DropConversationTool, conversation, cts.Token);
        var kept = await TextAsync(sweep, ChannelProtocol.ListKeptConversationsTool, [], cts.Token);
        var dropped = await TextAsync(sweep, ChannelProtocol.DropConversationTool, conversation, cts.Token);
        var left = await fixture.ExecAsRootAsync(
            $"ls -d /workspaces/{Key(_one)} /run/sandbox/tmp/{Key(_one)} 2>/dev/null; pgrep -fc '[s]essions/{Key(_one)}.held'; "
            + $"cat /workspaces/{Key(_two)}/note.md", cts.Token);
        var keptAfter = await TextAsync(sweep, ChannelProtocol.ListKeptConversationsTool, [], cts.Token);
        var again = await ExecAsync(one, "ls -A ~ /tmp | grep -c .", cts.Token);

        kept.ShouldContain($"\"conversationId\":\"{_one.ConversationId}\"");
        inAConversation.ShouldBe(KeptConversationsTools.NotTheSweep);
        dropped.ShouldBe("dropped");
        left.ShouldBe("0\ntheirs\n");
        keptAfter.ShouldNotContain(_one.ConversationId);
        keptAfter.ShouldContain(_two.ConversationId);
        // Only the two directories' own headings: nothing in either.
        Stdout(again).ShouldBe("2\n", again.ToString());
    }

    private static async Task<string> TextAsync(
        McpClient client, string tool, Dictionary<string, object?> arguments, CancellationToken ct) =>
        string.Join("\n", (await client.CallToolAsync(tool, arguments, cancellationToken: ct)).Content
            .OfType<TextContentBlock>().Select(c => c.Text));

    private static async Task<JsonElement> CallAsync(
        McpClient client, string tool, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
    }

    private static string Stdout(JsonElement result) =>
        result.TryGetProperty("stdout", out var stdout) ? stdout.GetString() ?? "" : result.ToString();

    private static async Task<JsonElement> ExecAsync(
        McpClient client, string command, CancellationToken ct, int? timeoutSeconds = null)
    {
        var result = await client.CallToolAsync("fs_exec", new Dictionary<string, object?>
        {
            ["path"] = "workspace", ["command"] = command, ["timeoutSeconds"] = timeoutSeconds
        }, cancellationToken: ct);
        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text))).RootElement.Clone();
    }
}