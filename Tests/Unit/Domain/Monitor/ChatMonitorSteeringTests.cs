using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Monitor;
using Domain.Prompts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// Steer now, as the agent takes it: a person's steer is a turn of its own, and it also ends their running
// turn at its next tool boundary — once the calls the model made have their results, before the model
// is asked again — so the steer is answered with everything done so far in view.
public class ChatMonitorSteeringTests
{
    [Fact]
    public async Task ASteerDuringAToolCall_EndsTheTurnAfterThatCallsResult_AndIsAnsweredNext()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("The other one is 7")]);
        await using var run = new ToolLoopRun(model, [lookUp]);

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true);
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBe([
            "user: look it up",
            "assistant: call look_up#call-1",
            "tool: result call-1 = 42",
            "user: no, the other one",
            "assistant: The other one is 7"
        ]);
        model.Requests.Count.ShouldBe(2);
        ToolLoopRun.Render(model.Requests[1]).TakeLast(2)
            .ShouldBe(["tool: result call-1 = 42", "user: no, the other one"]);
        // The cut turn is a whole turn: kept as any other, never marked stopped or failed, and read back
        // as a reply showing the tools it ran though it said nothing.
        run.Line().ShouldAllBe(m => !m.IsInterrupted() && !m.IsFailedTurn());
        ToolLoopRun.Render(Transcript.Shown(run.Line())).ShouldBe([
            "user: look it up",
            "tool: result call-1 = 42",
            "user: no, the other one",
            "assistant: The other one is 7"
        ]);
    }

    // Worked persistently, a message that cut in on the work is said to have (PersistentTurnNote), or the model
    // answers it and ends there. Both conversations read the same to it, a call's answer and then the person's
    // words: what the agent keeps of a stopped turn is all that tells them apart.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersistentWork_IsSaidToBeUnfinished_ToTheMessageThatSteeredIt_AndNotToOneAfterAStop(bool steered)
    {
        var persistent = new AgentConfigPatch { ReasoningEffort = AgentConfigPatch.PersistentEffort };
        var render = LocalTool.Answering("render", "rendered");
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([render.Call("call-1")], [lookUp.Call("call-2")]);
        await using var run = new ToolLoopRun(model, [render, lookUp]);

        run.Send("keep improving it", patch: persistent);
        await lookUp.Started;
        if (!steered)
        {
            run.Stop();
            await run.CancelHeardAsync();
        }

        run.Send("what colour is it?", steer: steered, patch: persistent);
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        var asked = model.Requests[2];
        asked[^2].Role.ShouldBe(ChatRole.Tool);
        PersistentTurnNote.AsSent(asked, m => m.GetExactEffort() == AgentConfigPatch.PersistentEffort)
            .Count(m => m.Text == PersistentTurnNote.MidWork).ShouldBe(steered ? 1 : 0);
    }

    // /compact steered into a running turn is a steer like any other: the turn ends once its calls have
    // their results, and does not resume. What runs next is the summary ask, which the host answers, with
    // everything the cut turn did among what is summarised.
    [Fact]
    public async Task ASummaryAskSteeredIntoARunningTurn_EndsItAfterTheCallsResult_AndIsTheAskThatRunsNext()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Conversation summarised.")]);
        await using var run = new ToolLoopRun(model, [lookUp]);

        run.Send("look it up");
        await lookUp.Started;
        run.Send("/compact", steer: true);
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBe([
            "user: look it up",
            "assistant: call look_up#call-1",
            "tool: result call-1 = 42",
            "user: /compact",
            "assistant: Conversation summarised."
        ]);
        var ask = model.Requests[1].Last(m => m.Role == ChatRole.User);
        ask.IsCompaction().ShouldBeTrue();
        run.Line().Single(m => m.Text == "/compact").GetEntryId().ShouldBe(ask.GetEntryId());
    }

    // The calls of one message run together, so the steer lands while some are done and some are not:
    // the turn still ends only once every one of them has its result, or the next request is refused.
    [Fact]
    public async Task ASteerDuringConcurrentCalls_LeavesEveryCallItsResult()
    {
        var slow = LocalTool.Held("slow", "slow done");
        var quick = LocalTool.Answering("quick", "quick done");
        var model = new ScriptedModel(
            [quick.Call("call-quick"), slow.Call("call-slow")], [new TextContent("Steered")]);
        await using var run = new ToolLoopRun(model, [slow, quick]);

        run.Send("both");
        await slow.Started;
        run.Send("stop there", steer: true);
        await run.AdmittedSoFarAsync();
        slow.Finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBe([
            "user: both",
            "assistant: call quick#call-quick",
            "assistant: call slow#call-slow",
            "tool: result call-quick = quick done",
            "tool: result call-slow = slow done",
            "user: stop there",
            "assistant: Steered"
        ]);
        model.Requests.Count.ShouldBe(2);
    }

    // A reply that never reaches a tool call has no boundary to stop at: it is said whole, and the steer
    // is simply the next turn.
    [Fact]
    public async Task ASteerDuringATextOnlyReply_LeavesItWhole_AndRunsNext()
    {
        var model = new ScriptedModel([new TextContent("The whole answer")], [new TextContent("And the steer's")]);
        var release = model.Hold(0);
        await using var run = new ToolLoopRun(model, []);

        run.Send("tell me");
        await Eventually.Until(() => model.Requests.Count == 1, "the reply to be under way");
        run.Send("shorter", steer: true);
        await run.AdmittedSoFarAsync();
        release();
        await run.FinishAsync();

        run.StoredLine().ShouldBe([
            "user: tell me",
            "assistant: The whole answer",
            "user: shorter",
            "assistant: And the steer's"
        ]);
    }

    // A fire acting for a person is theirs to steer as their own turn is (user's decision, 2026-12-09): a
    // login wake or a schedule they wrote is cut by their steer, which is answered next.
    [Fact]
    public async Task ASteerDuringAFireActingForItsSender_EndsTheFireAfterTheCallsResult_AndIsAnsweredNext()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("The other one is 7")]);
        await using var run = new ToolLoopRun(model, [lookUp]);

        run.Fire("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true);
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        run.StoredLine().Skip(1).ShouldBe([
            "assistant: call look_up#call-1",
            "tool: result call-1 = 42",
            "user: no, the other one",
            "assistant: The other one is 7"
        ]);
        model.Requests.Count.ShouldBe(2);
    }

    public enum NotTheirs
    {
        AnotherPersonsTurn,
        AnotherPersonsFire,
        NobodysFire
    }

    // Only the person the running turn acts for steers it: a steer into another member's turn, into a
    // fire acting for another member or into one acting for nobody waits for the turn to end and is then
    // answered as the next turn.
    [Theory]
    [InlineData(NotTheirs.AnotherPersonsTurn)]
    [InlineData(NotTheirs.AnotherPersonsFire)]
    [InlineData(NotTheirs.NobodysFire)]
    public async Task ASteerIntoATurnActingForSomebodyElse_OrNobody_RunsNextWithoutCutting(NotTheirs running)
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel(
            [lookUp.Call("call-1")], [new TextContent("It is 42")], [new TextContent("Steered")]);
        await using var run = new ToolLoopRun(model, [lookUp]);

        switch (running)
        {
            case NotTheirs.AnotherPersonsTurn:
                run.Send("look it up", from: ToolLoopRun.OtherPerson);
                break;
            case NotTheirs.AnotherPersonsFire:
                run.Fire("look it up", writtenBy: ToolLoopRun.OtherPerson);
                break;
            case NotTheirs.NobodysFire:
                run.Fire("look it up", delegated: false);
                break;
        }

        await lookUp.Started;
        run.Send("the other one", steer: true);
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        run.StoredLine().Skip(1).ShouldBe([
            "assistant: call look_up#call-1",
            "tool: result call-1 = 42",
            "assistant: It is 42",
            "user: the other one",
            "assistant: Steered"
        ]);
    }

    // Two messages steered into the same reply go in together: the hub drew both where the cut turn ended
    // and says so in its answer to that end, and the agent runs them as one turn, in the order they were
    // steered, answered once under the first one's key.
    [Fact]
    public async Task TwoSteersWaitingWhenTheCutTurnEnds_GoInTogether_AndAreAnsweredOnce()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Both answered")]);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBe([
            "user: look it up",
            "assistant: call look_up#call-1",
            "tool: result call-1 = 42",
            "user: no, the other one",
            "user: and in red",
            "assistant: Both answered"
        ]);
        model.Requests.Count.ShouldBe(2);
        ToolLoopRun.Render(model.Requests[1]).TakeLast(2).ShouldBe(["user: no, the other one", "user: and in red"]);

        // Read back as a reload draws it: the steered messages one after another, each its own entry, then
        // the one answer.
        var shown = Transcript.Shown(run.Line());
        ToolLoopRun.Render(shown).Skip(2).ShouldBe(["user: no, the other one", "user: and in red", "assistant: Both answered"]);
        shown.Skip(2).Select(m => m.GetEntryId()).Distinct().Count().ShouldBe(3);
        // Answered under the first steer's key; the second's key only ends, once, after that answer, since
        // the hub counts every steer it sent as a turn until its key ends.
        var steered = run.Replies.Where(r => r.TurnKey is "steer-1" or "steer-2").ToList();
        steered.Count(r => r is { IsComplete: true, TurnKey: "steer-1" }).ShouldBe(1);
        steered.Where(r => r.TurnKey == "steer-2")
            .Select(r => (r.ContentType, r.IsComplete)).ShouldBe([(ReplyContentType.StreamComplete, true)]);
        steered.Last().TurnKey.ShouldBe("steer-2");
    }

    // The hub drew both steers as the cut turn ended, but the second was still on its way through the pump:
    // the turn waits for it rather than answer the first alone and the second after.
    [Fact]
    public async Task ASteerDrawnTogetherButNotYetAdmitted_IsWaitedFor_AndGoesInWithTheFirst()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Both answered")]);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await Eventually.Until(
            () => run.Replies.Any(r => r is { IsComplete: true, TurnKey: not ("steer-1" or "steer-2") }), "the cut turn to end");
        await Eventually.Settle();
        model.Requests.Count.ShouldBe(1);

        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.FinishAsync();

        run.StoredLine().Skip(3).ShouldBe(["user: no, the other one", "user: and in red", "assistant: Both answered"]);
        model.Requests.Count.ShouldBe(2);
    }

    // A steer drawn together that the agent refused as it arrived (its member disabled meanwhile) is not
    // waited for: the others go in without it.
    [Fact]
    public async Task ASteerDrawnTogetherThatWasRefusedAsItArrived_IsNotWaitedFor()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("First answered")]);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Channel.WriteUnsigned(new ChannelMessage
        {
            ConversationId = ToolLoopRun.ConversationId,
            Content = "and in red",
            Sender = "Fran",
            ChannelId = "signalr",
            AgentId = ToolLoopRun.AgentId,
            Steer = true,
            TurnKey = "steer-2"
        });
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        // Before the channel's stream ends, which would end any wait too.
        await Eventually.Until(
            () => run.Replies.Any(r => r is { IsComplete: true, TurnKey: "steer-1" }), "the first steer to be answered");
        await run.FinishAsync();

        run.StoredLine().Skip(3).ShouldBe(["user: no, the other one", "assistant: First answered"]);
        run.Replies.Count(r => r is { IsComplete: true, TurnKey: "steer-1" }).ShouldBe(1);
    }

    // The steers went in together and the turn they make is running: a steer pressed now cuts it at its
    // next tool boundary, as a steer cuts any turn of its person's, and is answered next.
    [Fact]
    public async Task ASteerAfterTheSteersWentInTogether_CutsTheirTurn()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var again = LocalTool.Held("again", "43");
        var model = new ScriptedModel(
            [lookUp.Call("call-1")], [again.Call("call-2")], [new TextContent("The third answered")]);
        await using var run = new ToolLoopRun(
            model, [lookUp, again], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await again.Started;
        run.Send("in blue after all", steer: true, turnKey: "steer-3");
        await run.AdmittedSoFarAsync();
        again.Finish();
        await run.FinishAsync();

        run.StoredLine().Skip(3).ShouldBe([
            "user: no, the other one",
            "user: and in red",
            "assistant: call again#call-2",
            "tool: result call-2 = 43",
            "user: in blue after all",
            "assistant: The third answered"
        ]);
        model.Requests.Count.ShouldBe(3);
    }

    // Stopped once the steers went in together: the hub drew them, so it handed none back, and the turn is
    // kept as far as it got with both messages; had it handed them back, nothing of it is kept.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStopAfterTheSteersWentInTogether_KeepsTheirTurnOrNothing_AsTheHubHandedThemBack(bool handedBack)
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Both answered")]);
        model.Hold(1);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await Eventually.Until(() => model.Requests.Count == 2, "the steers' turn to be under way");
        run.Stop(returned: handedBack ? ["steer-1", "steer-2"] : ["queued-3"]);
        await run.FinishAsync();

        var cut = new[] { "user: look it up", "assistant: call look_up#call-1", "tool: result call-1 = 42" };
        run.StoredLine().ShouldBe(handedBack ? cut : [.. cut, "user: no, the other one", "user: and in red"]);
    }

    // Stopped before the cut turn's end was heard: the hub handed both steers back and says so in its answer
    // to that end, drawing nothing together, so neither runs.
    [Fact]
    public async Task SteersTheHubHandedBackAtTheCut_NeitherRuns()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: reply =>
            reply is { IsComplete: true, TurnKey: not ("steer-1" or "steer-2") }
                ? new ReplyReceipt(["steer-1", "steer-2"])
                : ReplyReceipt.None);

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await run.FinishAsync();

        model.Requests.Count.ShouldBe(1);
        run.StoredLine().ShouldBe(["user: look it up", "assistant: call look_up#call-1", "tool: result call-1 = 42"]);
    }

    // Every steer the hub drew where the cut turn ended ends exactly once, and every message it drew is in the
    // stored line, whichever way the agent leaves the step between that end and the steers' turn.
    // A stop ends their keys at the hub, which hands none back once it drew them: the messages are kept as a
    // stopped turn with no answer, and nothing runs after the stop.
    public enum GatheringExit
    {
        // Two steers drawn together, the stop landing while their turn is being set up.
        StopWhileTheyGather,

        // Two steers drawn together, the stop landing while the group waits for the second, not here yet:
        // the first is kept; the second, which never reached the agent, is nothing it can keep.
        StopWhileItWaitsForTheSecond,

        // One steer, the stop landing while its turn is being set up.
        StopBeforeALoneSteersTurn,

        // Two steers, the stop landing once their turn was handed to the agent but before its run reached the
        // history, which then decides nothing about it.
        StopBeforeTheirRunReachesTheHistory,

        // The steer reached the agent before the stop, which the group heard before it took the steer: the loop
        // takes it from the pending turns after the stop (the reader hands over what it buffered even once the
        // token fired), and keeps it there. The other way out, the group's end draining it, is
        // ADrawnSteerStillPendingWhenTheStopBreaksOffAnotherTurnsSetUp_IsKept_ByTheGroupsEnd.
        ReachesTheTurnAfterTheStop,

        // Two steers drawn together whose turn fails to set up: the error is answered once, every key ends,
        // and both messages are kept marked failed, for Retry to take.
        TheirTurnFailsToSetUp,

        // Two steers pressed, the second's emit heard by nobody: the hub drew only what was heard (a steer
        // still being sent is never drawn), so the agent is never told to wait for the second, and the first
        // is answered alone while the second goes back to the queue.
        TheSecondWasNeverHeard
    }

    [Theory]
    [InlineData(GatheringExit.StopWhileTheyGather)]
    [InlineData(GatheringExit.StopWhileItWaitsForTheSecond)]
    [InlineData(GatheringExit.StopBeforeALoneSteersTurn)]
    [InlineData(GatheringExit.StopBeforeTheirRunReachesTheHistory)]
    [InlineData(GatheringExit.ReachesTheTurnAfterTheStop)]
    [InlineData(GatheringExit.TheirTurnFailsToSetUp)]
    [InlineData(GatheringExit.TheSecondWasNeverHeard)]
    public async Task EveryDrawnSteer_EndsOnce_AndIsInTheStoredLine_HoweverTheGatheringIsLeft(GatheringExit exit)
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        var recall = new HeldRecall();
        var runs = new HeldRecall();
        var cutEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cutEndHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var two = exit is GatheringExit.StopWhileTheyGather or GatheringExit.StopBeforeTheirRunReachesTheHistory
            or GatheringExit.TheirTurnFailsToSetUp;
        var failed = exit == GatheringExit.TheirTurnFailsToSetUp;
        var answered = exit == GatheringExit.TheSecondWasNeverHeard;
        var stopped = !failed && !answered;
        string[] drawn = two || exit == GatheringExit.StopWhileItWaitsForTheSecond ? ["steer-1", "steer-2"] : ["steer-1"];
        await using var run = new ToolLoopRun(model, [lookUp], recall: recall, beforeRun: runs.BeforeRunAsync,
            receipts: SteeredTogetherAtTheCut(drawn),
            holdReply: async reply =>
            {
                if (exit == GatheringExit.ReachesTheTurnAfterTheStop
                    && reply is { ContentType: ReplyContentType.StreamComplete, IsComplete: true }
                    && ToolLoopRun.IsTheFirstTurns(reply))
                {
                    cutEndHeld.TrySetResult();
                    await cutEnd.Task.WaitAsync(TimeSpan.FromSeconds(60));
                }
            });
        var setUp = exit switch
        {
            GatheringExit.StopBeforeTheirRunReachesTheHistory => runs.Hold("and in red"),
            GatheringExit.TheirTurnFailsToSetUp => recall.Fail("and in red"),
            GatheringExit.TheSecondWasNeverHeard or GatheringExit.StopWhileItWaitsForTheSecond => Task.CompletedTask,
            _ => recall.Hold(two ? "and in red" : "no, the other one")
        };

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        if (two)
        {
            run.Send("and in red", steer: true, turnKey: "steer-2");
        }

        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        if (exit == GatheringExit.StopWhileItWaitsForTheSecond)
        {
            await Eventually.Until(
                () => run.Replies.Any(r => r is { IsComplete: true } && ToolLoopRun.IsTheFirstTurns(r)), "the cut turn to end");
            await Eventually.Settle();
            model.Requests.Count.ShouldBe(1);
            run.Stop(returned: []);
        }
        else if (exit == GatheringExit.ReachesTheTurnAfterTheStop)
        {
            await cutEndHeld.Task.WaitAsync(TimeSpan.FromSeconds(60));
            run.Stop(returned: []);
            await run.CancelHeardAsync();
            cutEnd.SetResult();
        }
        else if (stopped)
        {
            await setUp;
            run.Stop(returned: []);
        }

        await run.FinishAsync();

        string[] said = two ? ["user: no, the other one", "user: and in red"] : ["user: no, the other one"];
        run.StoredLine().Skip(3).ShouldBe(
            failed ? [.. said, $"assistant: {RefusalAnswers.SetupFailed}"]
            : answered ? [.. said, "assistant: Steered"]
            : said);
        run.Line().Skip(3).ShouldAllBe(m => m.IsFailedTurn() == failed && !m.IsInterrupted());
        model.Requests.Count.ShouldBe(answered ? 2 : 1);

        // Read back as a reload draws it, after the cut turn: each message its own entry, one after another;
        // stopped, no answer under them, as for any stopped turn; failed, the one error, drawn as an error
        // (a failed turn's reply), with its Retry.
        var shown = Transcript.Shown(run.Line()).Skip(2).ToList();
        ToolLoopRun.Render(shown).ShouldBe(run.StoredLine().Skip(3));
        shown.Select(m => m.Role == ChatRole.Assistant && m.IsFailedTurn())
            .ShouldBe([.. said.Select(_ => false), .. failed ? [true] : answered ? [false] : Array.Empty<bool>()]);
        shown.Select(m => m.GetEntryId()).Distinct().Count().ShouldBe(shown.Count);
        if (stopped)
        {
            // The stop ended every drawn key at the hub, which takes nothing after it; whatever the cancelled
            // turn still sends ends each key once at most.
            drawn.ShouldAllBe(key => run.Replies.Count(r => r.IsComplete && r.TurnKey == key) <= 1);
        }
        else
        {
            // Nothing is stopped, so the agent ends every key the hub holds a place for, once, and says what
            // went wrong, if anything did, once, under the key their turn answers under.
            drawn.ShouldAllBe(key => run.Replies.Count(r => r.IsComplete && r.TurnKey == key) == 1);
            run.Replies.Where(r => r.ContentType == ReplyContentType.Error && drawn.Contains(r.TurnKey))
                .Select(r => (r.TurnKey, r.Content)).ShouldBe(failed ? [("steer-1", RefusalAnswers.SetupFailed)] : []);
        }
    }

    // A drawn steer leaves the group by one of two ways once a stop lands: the loop takes it from the pending
    // turns after the stop (EveryDrawnSteer…'s ReachesTheTurnAfterTheStop row), or the loop is set up on another
    // turn as the stop lands and breaks off there, and the end of the group drains it from the pending turns.
    // This row is the second: two steers drawn together with a fire between them, which stops the gathering at
    // the first, so the second waits behind the fire while the first's turn is set up. Both are kept, the
    // fire is not (nobody drew it), and nothing runs after the stop.
    [Fact]
    public async Task ADrawnSteerStillPendingWhenTheStopBreaksOffAnotherTurnsSetUp_IsKept_ByTheGroupsEnd()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        var recall = new HeldRecall();
        await using var run = new ToolLoopRun(model, [lookUp], recall: recall,
            receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));
        var setUp = recall.Hold("no, the other one");

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Fire("check the oven");
        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await setUp;
        run.Stop(returned: []);
        await run.FinishAsync();

        run.StoredLine().Skip(3).ShouldBe(["user: no, the other one", "user: and in red"]);
        model.Requests.Count.ShouldBe(1);
        ToolLoopRun.Render(Transcript.Shown(run.Line()).Skip(2)).ShouldBe(["user: no, the other one", "user: and in red"]);
    }

    // Steers that went in together and failed are kept failed, both of them; the page's Retry sends the last
    // message alone, as it retries any failed turn. That retry takes the failed turn's place, as a reroll of a
    // merged turn answers it whole: the line keeps both messages once, then the one answer, and the model is
    // asked about both.
    [Fact]
    public async Task RetryingAFailedMergedTurn_ReplacesIt_AndItsAnswerCoversEveryMessage()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [], [new TextContent("Both answered")]);
        model.Fail(1);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"));

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Send("and in red", steer: true, turnKey: "steer-2");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await Eventually.Until(
            () => run.Replies.Any(r => r is { IsComplete: true, TurnKey: "steer-2" }), "the steers' turn to fail");
        run.Line().Skip(3).ShouldAllBe(m => m.IsFailedTurn());
        // Reloaded, both messages one after another, then the one error, drawn as a failed turn's.
        var failedShown = Transcript.Shown(run.Line()).Skip(2).ToList();
        ToolLoopRun.Render(failedShown).ShouldBe(
            ["user: no, the other one", "user: and in red", "assistant: An error occurred: the provider failed"]);
        failedShown.Select(m => m.Role == ChatRole.Assistant && m.IsFailedTurn()).ShouldBe([false, false, true]);
        var names = run.Line().Skip(3).Take(2).Select(m => m.GetEntryId()).ToList();

        run.Send("and in red", retryOf: names[^1]);
        await run.FinishAsync();

        run.StoredLine().Skip(3).ShouldBe(["user: no, the other one", "user: and in red", "assistant: Both answered"]);
        run.Line().ShouldAllBe(m => !m.IsFailedTurn());
        // Each keeps its name, so what was kept under it is still found by it.
        run.Line().Skip(3).Take(2).Select(m => m.GetEntryId()).ShouldBe(names);
        ToolLoopRun.Render(model.Requests[2]).TakeLast(2).ShouldBe(["user: no, the other one", "user: and in red"]);
    }

    // A steer the agent refuses only after the hub drew it together with another (the agent admits its messages
    // on its own time): the gathering waits for each drawn steer, so the refusal is said before the turn of the
    // others begins, under the refused steer's own key and ending it, and the answer comes after it, as for a
    // steer refused as it arrived (m1, m2, error(m2), answer).
    [Fact]
    public async Task ASteerRefusedAfterTheHubDrewItTogether_IsAnsweredBeforeTheOthersTurnBegins()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        var pumpHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = new ToolLoopRun(model, [lookUp], receipts: SteeredTogetherAtTheCut("steer-1", "steer-2"),
            holdReply: async reply =>
            {
                if (reply is { TurnKey: "held", IsComplete: true })
                {
                    pumpHeld.TrySetResult();
                    await releasePump.Task.WaitAsync(TimeSpan.FromSeconds(60));
                }
            });

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        run.Channel.WriteUnsigned(new ChannelMessage
        {
            ConversationId = ToolLoopRun.ConversationId, Content = "held", Sender = "nobody", ChannelId = "signalr",
            AgentId = ToolLoopRun.AgentId, TurnKey = "held"
        });
        await pumpHeld.Task.WaitAsync(TimeSpan.FromSeconds(60));
        // Unsigned, so refused as the agent admits it, which is only once the pump is let go.
        run.Channel.WriteUnsigned(new ChannelMessage
        {
            ConversationId = ToolLoopRun.ConversationId, Content = "and in red", Sender = "Fran", ChannelId = "signalr",
            AgentId = ToolLoopRun.AgentId, Steer = true, TurnKey = "steer-2"
        });
        lookUp.Finish();
        await Eventually.Until(
            () => run.Replies.Any(r => r.IsComplete && ToolLoopRun.IsTheFirstTurns(r)), "the cut turn to end");
        releasePump.SetResult();
        await run.FinishAsync();

        var after = run.Replies.SkipWhile(r => !(r.IsComplete && ToolLoopRun.IsTheFirstTurns(r))).Skip(1)
            .Where(r => r.TurnKey != "held")
            .Select(r => (r.TurnKey, r.ContentType, r.IsComplete)).ToList();
        after.ShouldBe([
            ("steer-2", ReplyContentType.Error, false), ("steer-2", ReplyContentType.StreamComplete, true),
            ("steer-1", ReplyContentType.Text, false), ("steer-1", ReplyContentType.StreamComplete, true)
        ]);
        run.StoredLine().Skip(3).ShouldBe(["user: no, the other one", "assistant: Steered"]);
    }

    // A stop's cancel tells the agent which steers it drew and which it handed back: a hub that names what it
    // returned (none, here) returns every steer it has not drawn, so one it does not name was drawn and is
    // kept; one it names is in its sender's composer and is not; and a hub from before, which names nothing,
    // leaves the agent dropping whatever waited, as it always did, rather than keep what it may have returned.
    [Theory]
    [InlineData("a hub from before", false)]
    [InlineData("nothing returned", true)]
    [InlineData("the steer returned", false)]
    public async Task AStopBeforeALoneSteersTurnStarts_KeepsIt_OnlyWhenTheCancelSaysItWasNotHandedBack(
        string cancel, bool kept)
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        var recall = new HeldRecall();
        await using var run = new ToolLoopRun(model, [lookUp], recall: recall);
        var setUp = recall.Hold("no, the other one");

        run.Send("look it up");
        await lookUp.Started;
        run.Send("no, the other one", steer: true, turnKey: "steer-1");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await setUp;
        run.Stop(returned: cancel switch
        {
            "a hub from before" => null,
            "nothing returned" => [],
            _ => ["steer-1"]
        });
        await run.FinishAsync();

        run.StoredLine().Skip(3).ShouldBe(kept ? ["user: no, the other one"] : []);
        model.Requests.Count.ShouldBe(1);
    }

    // Not only steers: every message the hub drew survives a stop that lands before its turn starts.
    // The hub's own first send opened the stream and its queued head was written as it was sent, both before
    // the stop's cancel, which names what the stop handed back (nothing here): either is on the person's page,
    // so it is kept as a stopped turn with no answer, and nothing runs after the stop. A fire is nobody's
    // message on the page, and a hub from before names nothing: both are dropped, as anything behind a cancel
    // always was.
    public enum StoppedBeforeItStarted
    {
        FirstSendWhileItsTurnIsSetUp,
        QueuedHeadWhileItsTurnIsSetUp,
        QueuedHeadBeforeItsRunReachesTheHistory,
        FireWhileItsTurnIsSetUp
    }

    [Theory]
    [InlineData(StoppedBeforeItStarted.FirstSendWhileItsTurnIsSetUp, true)]
    [InlineData(StoppedBeforeItStarted.FirstSendWhileItsTurnIsSetUp, false)]
    [InlineData(StoppedBeforeItStarted.QueuedHeadWhileItsTurnIsSetUp, true)]
    [InlineData(StoppedBeforeItStarted.QueuedHeadWhileItsTurnIsSetUp, false)]
    [InlineData(StoppedBeforeItStarted.QueuedHeadBeforeItsRunReachesTheHistory, true)]
    [InlineData(StoppedBeforeItStarted.FireWhileItsTurnIsSetUp, true)]
    public async Task AMessageTheHubDrew_StoppedBeforeItsTurnStarted_IsKeptUnanswered_WhenTheCancelSaysWhatWentBack(
        StoppedBeforeItStarted which, bool namesWhatWentBack)
    {
        var model = new ScriptedModel([new TextContent("It is 42")], [new TextContent("never")]);
        var recall = new HeldRecall();
        var runs = new HeldRecall();
        await using var run = new ToolLoopRun(model, [], recall: recall, beforeRun: runs.BeforeRunAsync);
        const string said = "and then this";
        var setUp = which == StoppedBeforeItStarted.QueuedHeadBeforeItsRunReachesTheHistory
            ? runs.Hold(said)
            : recall.Hold(said);

        string[] before = [];
        if (which != StoppedBeforeItStarted.FirstSendWhileItsTurnIsSetUp)
        {
            run.Send("look it up");
            await Eventually.Until(() => run.StoredLine().Count == 2, "the turn before to end");
            before = ["user: look it up", "assistant: It is 42"];
        }

        if (which == StoppedBeforeItStarted.FireWhileItsTurnIsSetUp)
        {
            run.Fire(said);
        }
        else
        {
            run.Send(said);
        }

        await setUp;
        run.Stop(returned: namesWhatWentBack ? [] : null);
        await run.FinishAsync();

        var kept = namesWhatWentBack && which != StoppedBeforeItStarted.FireWhileItsTurnIsSetUp;
        run.StoredLine().ShouldBe(kept ? [.. before, $"user: {said}"] : before);
        model.Requests.Count.ShouldBe(before.Length / 2);
        run.Line().ShouldAllBe(m => !m.IsFailedTurn() && !m.IsInterrupted());
        // A reload draws it as any stopped turn: the message, with nothing under it.
        ToolLoopRun.Render(Transcript.Shown(run.Line())).ShouldBe(run.StoredLine());
    }

    // Kept as the summary ask it is, or the page offers to continue it and a model later reads it as words.
    [Fact]
    public async Task ASummaryAsk_StoppedBeforeItsTurnStarted_IsKeptAsOne()
    {
        var runs = new HeldRecall();
        await using var run = new ToolLoopRun(
            new ScriptedModel([new TextContent("It is 42")]), [], beforeRun: runs.BeforeRunAsync);
        run.Send("look it up");
        await Eventually.Until(() => run.StoredLine().Count == 2, "the turn before to end");
        var held = runs.Hold("/compact");

        run.Send("/compact");
        await held;
        run.Stop(returned: []);
        await run.FinishAsync();

        run.Line().Single(m => m.Text == "/compact").IsCompaction().ShouldBeTrue();
        Continuation.CanCarryOn(run.Line()).ShouldBeFalse();
    }

    // Asked of every message as its turn is set up, as memory recall is, and of every run before it reaches the
    // agent: a message the test names holds its turn there until the turn is cancelled.
    private sealed class HeldRecall : IMemoryRecallHook
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new();

        public Task Hold(string text) =>
            _held.GetOrAdd(text, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .Task.WaitAsync(TimeSpan.FromSeconds(60));

        private readonly ConcurrentDictionary<string, byte> _failing = new();

        // The message's recall fails, as a store recall reads may be down: its turn fails to set up.
        public Task Fail(string text)
        {
            _failing[text] = 0;
            return Task.CompletedTask;
        }

        public async Task<MemoryExtraction?> EnrichAsync(
            ChatMessage message, Account? account, string? conversationId, string? agentId, AgentSession thread,
            CancellationToken ct)
        {
            if (_failing.ContainsKey(message.Text))
            {
                throw new InvalidOperationException("recall is down");
            }

            if (_held.TryGetValue(message.Text, out var held))
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            return null;
        }

        public async Task BeforeRunAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct)
        {
            if (messages.Select(m => _held.GetValueOrDefault(m.Text)).FirstOrDefault(h => h is not null) is { } held)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        }
    }

    // What the hub answers the cut turn's end with, as it draws the steers waiting there.
    private static Func<SendReplyParams, ReplyReceipt> SteeredTogetherAtTheCut(params string[] steers) =>
        reply => reply.IsComplete && !steers.Contains(reply.TurnKey)
            ? ReplyReceipt.None with { SteeredTogether = steers }
            : ReplyReceipt.None;

    // A worker runs inside its parent's tool call on options of its own, so the parent's steer never
    // cuts the worker's loop: the worker finishes its task, and the parent's turn ends once the call
    // that ran it returns.
    [Fact]
    public async Task AParentsSteer_LetsItsWorkerFinish_AndCutsTheParentAfterTheWorkersCall()
    {
        var dig = LocalTool.Held("dig", "dug");
        var workerModel = new ScriptedModel([dig.Call("dig-1")], [new TextContent("The hole is dug")]);
        var worker = new ToolLoopRun.Worker(workerModel, [dig]);
        var model = new ScriptedModel([worker.Call("call-1", "dig a hole")], [new TextContent("Steered")]);
        await using var run = new ToolLoopRun(model, [], worker: worker);

        run.Send("get it dug");
        await dig.Started;
        run.Send("never mind", steer: true);
        await run.AdmittedSoFarAsync();
        dig.Finish();
        await run.FinishAsync();

        workerModel.Requests.Count.ShouldBe(2);
        var line = run.StoredLine();
        line.Take(2).ShouldBe(["user: get it dug", $"assistant: call {worker.Call("call-1", "").Name}#call-1"]);
        line[2].ShouldStartWith("tool: result call-1 = ");
        line[2].ShouldContain("The hole is dug");
        line.Skip(3).ShouldBe(["user: never mind", "assistant: Steered"]);
        model.Requests.Count.ShouldBe(2);
    }

    // The chat hub hands a steer still waiting back to its sender when they stop the reply, so the
    // agent must not run it: it is dropped with the rest of what waited behind the cancelled turn.
    [Fact]
    public async Task AStopWithASteerPending_DropsTheSteer()
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        await using var run = new ToolLoopRun(model, [lookUp]);

        run.Send("look it up");
        await lookUp.Started;
        run.Send("the other one", steer: true);
        await run.AdmittedSoFarAsync();
        run.Stop();
        await run.FinishAsync();

        model.Requests.Count.ShouldBe(1);
        run.StoredLine().ShouldNotContain("user: the other one");
        run.StoredLine().First().ShouldBe("user: look it up");
    }

    // A stop landing just as the steered turn ended: the agent has started the steer's turn, but the hub
    // had not heard the steered one end, so it handed the steer back to its sender's composer and says so
    // on the cancel. The agent keeps nothing of that turn, or the person would have the steer twice, once
    // in their composer and once in the conversation; a stopped turn the hub did not hand back is kept
    // as far as it got, as any stopped turn is.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopAfterTheSteersTurnStarted_KeepsNothingOfIt_WhenTheHubHandedItBack(bool handedBack)
    {
        var lookUp = LocalTool.Held("look_up", "42");
        var model = new ScriptedModel([lookUp.Call("call-1")], [new TextContent("Steered")]);
        model.Hold(1);
        await using var run = new ToolLoopRun(model, [lookUp]);

        run.Send("look it up");
        await lookUp.Started;
        run.Send("the other one", steer: true, turnKey: "steer-1");
        await run.AdmittedSoFarAsync();
        lookUp.Finish();
        await Eventually.Until(() => model.Requests.Count == 2, "the steer's turn to be under way");
        run.Stop(returned: handedBack ? ["steer-1", "queued-2"] : ["queued-2"]);
        await run.FinishAsync();

        var cut = new[] { "user: look it up", "assistant: call look_up#call-1", "tool: result call-1 = 42" };
        run.StoredLine().ShouldBe(handedBack ? cut : [.. cut, "user: the other one"]);
    }

    // A clear discards the conversation whole, its first turn too, which has no line yet to be missing from:
    // kept as a stopped turn is, it would bring back what the person just cleared. So does one that comes while
    // a stop before it is still tearing down, of the turn it stopped and of what the hub drew behind it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClearDuringTheFirstTurn_KeepsNothing_AStopStillTearingDownIncluded(bool stoppedFirst)
    {
        var lookUp = LocalTool.HeldPastAStop("look_up", "42");
        await using var run = new ToolLoopRun(new ScriptedModel([lookUp.Call("call-1")]), [lookUp]);

        run.Send("look it up");
        await lookUp.Started;
        run.Send("the other one", turnKey: "queued-1");
        await run.AdmittedSoFarAsync();
        if (stoppedFirst)
        {
            run.Stop(returned: []);
            await run.CancelHeardAsync();
        }

        run.Clear();
        await run.ClearedAsync();
        lookUp.Finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBeEmpty();
    }
}