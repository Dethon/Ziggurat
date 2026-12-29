using System.Text.Json;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.Domain.Monitor;
using Tests.Unit.Infrastructure.Helpers;

namespace Tests.Unit.Infrastructure.Agents;

// A side chat's agent beside its main chat's, both over the real tool loop and history: what its model is sent while
// the main chat's reply is still being written, and once it is over.
public class McpAgentSideChatTests
{
    private static readonly AgentKey _main = new("1:1", "jonas");
    private static readonly AgentKey _side = new("2:2", "jonas");

    private readonly InMemoryLines _lines = new();
    private readonly TurnsUnderWay _turns = new();

    [Fact]
    public async Task ASideChatsModel_ReadsTheRunningTurnsFinishedSteps_AsTheMainChatsOwnDoes()
    {
        var (read, build) = (LocalTool.Answering("read", new string('x', 20_000)), LocalTool.Held("build", "ok"));
        var mains = new ScriptedModel(
            [new TextContent("Reading it."), read.Call("c1")], [new TextContent("Building."), build.Call("c2")], [new TextContent("All done.")]);
        var sides = new ScriptedModel([new TextContent("It is building.")], [new TextContent("It has.")]);
        await using var main = Agent(mains, _main, null, read, build);
        await using var side = Agent(sides, _side, _main);
        var (mainThread, sideThread) = (await ThreadAsync(main, _main), await ThreadAsync(side, _side));

        var reply = main.RunAsync([Said("fix it")], mainThread);
        await build.Started;
        await side.RunAsync([Aside("what is it doing?")], sideThread);

        // Word for word what the main chat's own model was last sent, and the question after it.
        var asked = sides.Requests[0];
        ToolLoopRun.Render(asked.SkipLast(1)).ShouldBe(ToolLoopRun.Render(mains.Requests[1]));
        asked[^1].GetSideChat().ShouldBe(new SideChatNote(
            ReadsMain: true, Replying: true, UnderWay: "assistant: Building.\nassistant called build {} (still running)"));

        build.Finish();
        await reply;
        await side.RunAsync([Aside("has it finished?")], sideThread);

        ToolLoopRun.Render(sides.Requests[1].Skip(asked.Count)).ShouldBe(
        [
            "assistant: It is building.", "assistant: Building.", "assistant: call build#c2", "tool: result c2 = ok",
            "assistant: All done.", "user: has it finished?"
        ]);
        sides.Requests[1][^1].GetSideChat().ShouldBe(new SideChatNote(ReadsMain: true));
        Transcript.Shown(_lines.Line(_side.ToString())).Select(m => m.Text)
            .ShouldBe(["what is it doing?", "It is building.", "has it finished?", "It has."]);
        _turns.Of(_main.ToString()).ShouldBeNull();
    }

    // Stopped, the turn is over for whoever reads it as for whoever asked it.
    [Fact]
    public async Task ATurnStoppedInTheMainChat_IsNoLongerRunning()
    {
        var build = LocalTool.Held("build", "ok");
        await using var main = Agent(new ScriptedModel([build.Call("c1")]), _main, null, build);
        using var stop = new CancellationTokenSource();
        var reply = main.RunAsync([Said("fix it")], await ThreadAsync(main, _main), cancellationToken: stop.Token);
        await build.Started;
        _turns.Of(_main.ToString()).ShouldNotBeNull();

        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => reply);

        _turns.Of(_main.ToString()).ShouldBeNull();
    }

    // Its sender lost the main chat: not a word of it since. Nor is there news in a message that asks nothing new, which
    // would come between the words cut off and the ones that carry them on.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AMessageThatReadsNoNews_IsSentWithNone(bool readsMain, bool continues)
    {
        await _lines.Store.AppendMessagesAsync(_main.ToString(), [Said("their own business")]);
        var model = new ScriptedModel([new TextContent("ok")]);
        await using var side = Agent(model, _side, _main);
        var asked = Said("and?");
        asked.SetSideChat(new SideChatNote(readsMain));
        if (continues)
        {
            asked.MarkContinuation();
        }

        await side.RunAsync([asked], await ThreadAsync(side, _side));

        model.Requests.ShouldHaveSingleItem().Select(m => m.Text).ShouldNotContain("their own business");
    }

    private McpAgent Agent(ScriptedModel model, AgentKey key, AgentKey? beside, params LocalTool[] tools) => new(
        TestAgentSpec.Named(key.ConversationId) with { MainChat = beside },
        new ToolApprovalChatClient(model, new TestApprovalHandler(ToolApprovalResult.Approved), key.ConversationId, ["*"]),
        _lines.Store, NoOpMetricsPublisher.Instance, TimeProvider.System, [.. tools.Select(t => t.Tool)], [], turns: _turns);

    private static async Task<Microsoft.Agents.AI.AgentSession> ThreadAsync(McpAgent agent, AgentKey key) =>
        await agent.DeserializeSessionAsync(JsonSerializer.SerializeToElement(key.ToString()));

    private static ChatMessage Said(string text) => new(ChatRole.User, text);

    private static ChatMessage Aside(string text)
    {
        var message = Said(text);
        message.SetSideChat(new SideChatNote(ReadsMain: true));
        return message;
    }
}