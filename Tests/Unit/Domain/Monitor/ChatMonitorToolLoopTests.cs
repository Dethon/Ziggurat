using Domain.Agents;
using Domain.DTOs;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// The conversation group over the agent's real tool loop: a person's message reaches the approval
// client the deployment builds, a scripted model calls a local tool through it, and what the person
// is sent and what the conversation keeps are read where a channel and the store would read them.
public class ChatMonitorToolLoopTests
{
    [Fact]
    public async Task APersonsMessage_RunsTheToolTheModelCalls_AndKeepsTheWholeTurn()
    {
        var lookUp = LocalTool.Answering("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("It is 42")]);
        await using var run = new ToolLoopRun(model, [lookUp]);

        run.Send("what is it?");
        await run.FinishAsync();

        run.Replies.Select(r => (r.ContentType, r.Content))
            .ShouldBe([(ReplyContentType.Text, "It is 42"), (ReplyContentType.StreamComplete, "")]);
        run.StoredLine().ShouldBe([
            "user: what is it?",
            "assistant: call look_up#call-1",
            "tool: result call-1 = 42",
            "assistant: It is 42"
        ]);
        model.Requests.Count.ShouldBe(2);
        ToolLoopRun.Render(model.Requests[1]).ShouldContain("tool: result call-1 = 42");
        run.Channel.AskedApprovals.ShouldBeEmpty();
    }

    // A channel read aloud says what the turn said before a call as the call reaches it, and puts its question after
    // those words: asked first, the question would be put over them.
    [Fact]
    public async Task ACallToBeAskedAbout_ReachesTheChannel_BeforeItIsAsked()
    {
        var unlock = LocalTool.Answering("unlock", "never run");
        var model = new ScriptedModel([new TextContent("Opening the door."), unlock.Call("call-1")]);
        var arriving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = new ToolLoopRun(model, [], refused: [unlock], showsToolCalls: true, holdReply: reply =>
        {
            if (reply.ContentType != ReplyContentType.ToolCall)
            {
                return Task.CompletedTask;
            }

            arriving.TrySetResult();
            return taken.Task;
        });

        run.Send("open the door");
        await arriving.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await Eventually.Settle();
        run.Replies.Select(r => r.Content).ShouldBe(["Opening the door."]);
        run.Channel.AskedApprovals.ShouldBeEmpty();

        taken.SetResult();
        await run.FinishAsync();
        run.Channel.AskedApprovals.Count.ShouldBe(1);
    }

    // Steering ends a turn at a tool boundary through FunctionInvocationContext.Terminate, the flag a
    // turned-down approval sets. With concurrency on — the approval client's setting — the library runs
    // every call of the batch to its end before it looks at the flag, wherever in the batch the call that
    // set it was written, so each call keeps its result and the model is not asked again.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ACallEndingTheLoop_InAConcurrentBatch_LeavesEveryCallItsResult_AndAsksTheModelNoMore(int endingAt)
    {
        var slow = LocalTool.Held("slow", "slow done");
        var quick = LocalTool.Answering("quick", "quick done");
        var refused = LocalTool.Answering("refused", "never run");
        List<FunctionCallContent> batch = [slow.Call("call-slow"), quick.Call("call-quick")];
        batch.Insert(endingAt, refused.Call("call-refused"));
        var model = new ScriptedModel([.. batch], [new TextContent("never said")]);
        await using var run = new ToolLoopRun(model, [slow, quick], refused: [refused]);

        run.Send("go");
        await slow.Started;
        await Eventually.Until(() => run.Channel.AskedApprovals.Count == 1, "the refused call to be asked about");
        await Eventually.Settle();
        run.Replies.ShouldBeEmpty("the turn waits for the call still in flight");
        slow.Finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBe([
            "user: go",
            .. batch.Select(c => $"assistant: call {c.Name}#{c.CallId}"),
            .. batch.Select(c => $"tool: result {c.CallId} = {Result(c.CallId)}")
        ]);
        model.Requests.Count.ShouldBe(1);
        run.Replies.Select(r => r.ContentType).ShouldBe([ReplyContentType.StreamComplete]);
    }

    private static string Result(string callId) => callId switch
    {
        "call-slow" => "slow done",
        "call-quick" => "quick done",
        _ => ApprovalRejection.ResultFor("refused")
    };
}