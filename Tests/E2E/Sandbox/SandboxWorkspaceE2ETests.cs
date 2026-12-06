using System.Text.Json;
using Domain.Channels;
using Domain.DTOs.Channel;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sandbox;

// A conversation's workspace as the image really keeps it: mounted for its commands at the one name
// everybody uses, reached by its file tools under the same name, and nobody else's. The home beside
// it is every conversation's. Only here are the two uids, the launcher's mount and the keeping
// directory's permissions real; SandboxWorkspaceTests holds the file tools' half over a plain disk.
[Trait("Category", "E2E")]
[Collection(SandboxE2ECollection.Name)]
public class SandboxWorkspaceE2ETests(SandboxE2EFixture fixture)
{
    private readonly ConversationContext _one = TestTurns.Of($"ws-one-{Guid.NewGuid():N}");
    private readonly ConversationContext _two = TestTurns.Of($"ws-two-{Guid.NewGuid():N}");

    private static string Key(ConversationContext conversation) => ConversationKey.TryOf(conversation)!.Segment;

    [SkippableFact]
    public async Task ACommandsHome_IsItsConversationsWorkspace_WhichItsFileToolsReachByTheSameName()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);

        var wrote = await ExecAsync(one, "workspace", "echo $HOME; pwd; echo mine > ~/note.md; stat -c '%u:%a' ~", cts.Token);
        var read = await CallAsync(one, "fs_read", new() { ["path"] = "workspace/note.md" }, cts.Token);
        var created = await CallAsync(one, "fs_create", new()
        {
            ["path"] = "workspace/made/by-tool.md", ["content"] = "tool\n", ["overwrite"] = false, ["createDirectories"] = true
        }, cts.Token);
        var seen = await ExecAsync(one, "", "cat ~/made/by-tool.md && chmod +x ~/made/by-tool.md && echo mine-to-change", cts.Token);
        var others = await ExecAsync(two, "workspace", "echo $HOME; ls -A ~ | wc -l", cts.Token);
        var othersInfo = await CallAsync(two, "fs_info", new() { ["path"] = "workspace/note.md" }, cts.Token);

        Stdout(wrote).ShouldBe($"/workspace\n/workspace\n{SandboxE2EFixture.Uid}:2770\n", wrote.ToString());
        wrote.GetProperty("cwd").GetString().ShouldBe("workspace");
        read.GetProperty("content").GetString()!.ShouldContain("mine");
        created.GetProperty("filePath").GetString().ShouldBe("workspace/made/by-tool.md");
        Stdout(seen).ShouldBe("tool\nmine-to-change\n", seen.ToString());
        Stdout(others).ShouldBe("/workspace\n0\n", others.ToString());
        othersInfo.GetProperty("exists").GetBoolean().ShouldBeFalse();
    }

    // Every command runs as the same user, so nothing but the mount and the keeping directory's
    // permissions stands between one conversation's command and another's files; the file tools run
    // as the server, which can enter any of them, and are held by the view.
    [SkippableFact]
    public async Task AnothersWorkspace_IsReachedByNoCommandAndNoFileTool()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);
        await ExecAsync(two, "", "echo theirs > ~/secret.md", cts.Token);
        var theirs = $"/workspaces/{Key(_two)}";

        var reached = await ExecAsync(one, "",
            $"ls /workspaces; echo \"list $?\"; cat {theirs}/secret.md; echo \"read $?\"; cd {theirs}; echo \"enter $?\"; "
            + $"ln -s {theirs} ~/door && cat ~/door/secret.md; echo \"link $?\"", cts.Token);
        var startedIn = await Task.WhenAll(new[] { $"workspaces/{Key(_two)}", "workspace/door" }
            .Select(cwd => ExecAsync(one, cwd, "cat secret.md", cts.Token)));
        var byName = await CallAsync(one, "fs_read", new() { ["path"] = $"workspaces/{Key(_two)}/secret.md" }, cts.Token);
        var byLink = await CallAsync(one, "fs_read", new() { ["path"] = "workspace/door/secret.md" }, cts.Token);
        var walked = await CallAsync(one, "fs_glob", new() { ["basePath"] = "", ["pattern"] = "workspaces/**" }, cts.Token);

        Stdout(reached).ShouldBe("list 2\nread 1\nenter 1\nlink 1\n", reached.ToString());
        Stdout(reached).ShouldNotContain("theirs");
        startedIn.ShouldAllBe(r => r.GetProperty("message").GetString()!.Contains("another conversation's own files"));
        byName.GetProperty("message").GetString()!.ShouldContain("another conversation's own files");
        byLink.GetProperty("message").GetString()!.ShouldContain("another conversation's own files");
        walked.TryGetProperty("entries", out var entries).ShouldBeTrue(walked.ToString());
        entries.GetArrayLength().ShouldBe(0, walked.ToString());
    }

    // A schedule's or watch's fire is a conversation of its own, working where it was written: its
    // command's home is that conversation's workspace, and the launcher records it as the fire.
    [SkippableFact]
    public async Task AFiresCommand_RunsInTheWorkspaceOfTheConversationThatWroteIt()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var fired = TestTurns.Of($"sched-{Guid.NewGuid():N}") with
        {
            WorkspaceOf = new ConversationRef(_one.AgentId, _one.ConversationId)
        };
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var fire = await fixture.ConnectAsync(cts.Token, fired);
        await ExecAsync(one, "", "echo left-for-the-fire > ~/todo.md", cts.Token);

        var read = await ExecAsync(fire, "workspace", "cat todo.md", cts.Token);

        Stdout(read).ShouldBe("left-for-the-fire\n", read.ToString());
        (await fixture.LogAsync(cts.Token)).ShouldContain($"sandbox-launcher: exec conversation={Key(fired)} ");
    }

    // What conversations share is the home, and what a command downloads to use again is kept there:
    // a wheel or a speech model is fetched once for the household, not once a conversation.
    [SkippableFact]
    public async Task TheHome_IsEveryConversations_AndDownloadsAreKeptThere()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var one = await fixture.ConnectAsync(cts.Token, _one);
        await using var two = await fixture.ConnectAsync(cts.Token, _two);
        var name = $"shared-{Guid.NewGuid():N}.md";

        await ExecAsync(one, "", $"echo ours > {SandboxE2EFixture.ContainerWorkspace}/{name}", cts.Token);
        var read = await ExecAsync(two, "", $"cat {SandboxE2EFixture.ContainerWorkspace}/{name}", cts.Token);
        var caches = await ExecAsync(two, "", "pip cache dir; npm config get cache; uv cache dir", cts.Token);

        Stdout(read).ShouldBe("ours\n", read.ToString());
        Stdout(caches).ShouldBe(
            "/home/sandbox_user/.cache/pip\n/home/sandbox_user/.npm\n/home/sandbox_user/.cache/uv\n", caches.ToString());
    }

    private static string Stdout(JsonElement result) =>
        result.TryGetProperty("stdout", out var stdout) ? stdout.GetString()! : result.ToString();

    private static Task<JsonElement> ExecAsync(McpClient client, string path, string command, CancellationToken ct) =>
        CallAsync(client, "fs_exec", new() { ["path"] = path, ["command"] = command, ["timeoutSeconds"] = 60 }, ct);

    private static async Task<JsonElement> CallAsync(
        McpClient client, string tool, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
    }
}