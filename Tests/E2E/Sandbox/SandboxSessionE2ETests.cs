using System.Text.Json;
using Domain.Channels;
using Domain.DTOs.Channel;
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
            $"ps -o args= -p {pid}; kill {pid} && echo stopped; sleep 0.3; ps -p {pid} >/dev/null || echo gone", cts.Token);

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
        await ExecAsync(one, "echo theirs > ~/secret.md; cd ~; nohup sleep 300 >/dev/null 2>&1 &", cts.Token);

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
        var sibling = ExecAsync(one, "sleep 6; echo sibling-finished", cts.Token);

        var timedOut = await ExecAsync(one, "(setsid sleep 301 &) ; sleep 60", cts.Token, timeoutSeconds: 2);
        var left = await ExecAsync(one, "ps -e -o args= | grep -c '^sleep 301'", cts.Token);

        timedOut.GetProperty("timedOut").GetBoolean().ShouldBeTrue(timedOut.ToString());
        Stdout(left).ShouldBe("0\n", left.ToString());
        Stdout(await sibling).ShouldBe("sibling-finished\n");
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