using Domain.Conversations;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// A reply the person stopped was said as far as it got: the turn keeps the person's message and what
// streamed before the stop, marked interrupted, and the model reads it from then on. A tool call is
// kept only with its result, since a call with no answer is no conversation the model can continue.
public partial class TurnOnLineTests
{
    [Fact]
    public void AStopMidText_KeepsWhatWasSaid_MarkedInterrupted_AndTheNextTurnReadsIt()
    {
        Take(new TurnEnding.Stopped(), Said("hola"), Streamed(new TextContent("Once upon ")));

        _line.Select(m => (m.Role.Value, m.Text, m.IsInterrupted())).ShouldBe(
            [("user", "hola", false), ("assistant", "Once upon ", true)]);
        Take(Answered("ok"), Said("sigue")).Select(m => m.Text).ShouldBe(["hola", "Once upon ", "sigue"]);
    }

    // The reply had ended as the stop landed: a whole one, kept as one, unmarked.
    [Fact]
    public void AStopAsTheReplyEnded_KeepsItWhole_Unmarked()
    {
        Take(
            new TurnEnding.Stopped([new ChatMessage(ChatRole.Assistant, "Once upon a time")]), Said("hola"),
            Streamed(new TextContent("Once upon a time")));

        _line.Select(m => (m.Role.Value, m.Text, m.IsInterrupted())).ShouldBe(
            [("user", "hola", false), ("assistant", "Once upon a time", false)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStopBeforeAnyWord_KeepsThePersonsMessageAlone_NotAsFailed(bool thought)
    {
        Take(new TurnEnding.Stopped(), Said("hola"), thought ? [Streamed(new TextReasoningContent("thinking"))] : []);

        _line.Select(m => (m.Role.Value, m.Text, m.IsFailedTurn())).ShouldBe([("user", "hola", false)]);
    }

    // Stopped with a call out: the round before it stands, and the call with no answer goes.
    [Fact]
    public void AStopWithACallOut_KeepsEveryCallThatWasAnswered_AndNoOther()
    {
        Take(
            new TurnEnding.Stopped(), Said("hola"),
            Streamed("m1", new TextContent("Let me look. "), new FunctionCallContent("c1", "lookup"), new FunctionCallContent("c2", "lookup")),
            Streamed("t1", new FunctionResultContent("c1", "found")),
            Streamed("m2", new FunctionCallContent("c3", "lookup")));

        _line.Select(m => m.Role.Value).ShouldBe(["user", "assistant", "tool"]);
        _line.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ShouldBe(["c1"]);
    }

    // Stopped while it worked, before a word of its answer: the rounds that finished are kept, and the
    // last of what was kept says the turn was cut, or nothing would say it can be carried on.
    [Fact]
    public void AStopBetweenToolCalls_BeforeAnyWord_MarksTheLastResultKept()
    {
        Take(
            new TurnEnding.Stopped(), Said("hola"),
            Streamed("m1", new FunctionCallContent("c1", "lookup")), Streamed("t1", new FunctionResultContent("c1", "found")));

        _line.Select(m => (m.Role.Value, m.IsInterrupted())).ShouldBe(
            [("user", false), ("assistant", false), ("tool", true)]);
        Continuation.CanCarryOn(_line).ShouldBeTrue();
    }

    // Its words came before the calls it finished: the mark stays on the words, which is where a page
    // shows a reply was stopped.
    [Fact]
    public void AStopBetweenToolCalls_AfterItsWords_MarksTheWords()
    {
        Take(
            new TurnEnding.Stopped(), Said("hola"),
            Streamed("m1", new TextContent("Let me look. "), new FunctionCallContent("c1", "lookup")),
            Streamed("t1", new FunctionResultContent("c1", "found")));

        _line.Select(m => (m.Role.Value, m.IsInterrupted())).ShouldBe(
            [("user", false), ("assistant", true), ("tool", false)]);
        Continuation.CanCarryOn(_line).ShouldBeTrue();
    }

    // A provider may refuse a call whose reasoning was taken from it, so the reasoning beside a kept call
    // stays. Any other goes.
    [Fact]
    public void AStopAfterAToolCall_KeepsTheReasoningThatLedToIt_AndNoOther()
    {
        Take(
            new TurnEnding.Stopped(), Said("hola"),
            Streamed("m1", new TextReasoningContent("I should look"), new FunctionCallContent("c1", "lookup")),
            Streamed("t1", new FunctionResultContent("c1", "found")),
            Streamed("m2", new TextReasoningContent("and now"), new TextContent("Found")));

        _line.SelectMany(m => m.Contents).OfType<TextReasoningContent>().ShouldHaveSingleItem().Text.ShouldBe("I should look");
    }

    // A turn worked persistently ends by its person's stop, and its conversation's summary ends on one of
    // its rounds (CompactedConversation): the turn after must still find that round, or it reads the
    // whole conversation again exactly where a summary matters most.
    [Fact]
    public void TheNextTurn_StillFindsTheRoundASummaryEndedOn()
    {
        Take(
            new TurnEnding.Stopped(), Said("hola"),
            Streamed("m1", new FunctionCallContent("c1", "lookup")), Streamed("t1", new FunctionResultContent("c1", "found")));

        var read = CompactedConversation.AsRead(
            Take(Answered("ok"), Said("sigue")), ConversationCompaction.AfterCall("c1", "what was done"));

        read[0].Text.ShouldBe(CompactionPrompt.Summarised("what was done"));
        read[1].Text.ShouldBe("hola");
        read[^1].Text.ShouldBe("sigue");
        read.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ShouldBeEmpty();
    }

    // Deleting a topic, or clearing a chat, stops its reply and removes the conversation at once; the
    // stopped turn kept after that would bring back what the person removed.
    [Fact]
    public void AStoppedTurn_WhoseLineWasRemovedMeanwhile_IsNotKept()
    {
        Take(Answered("answered"), Said("earlier"));

        Take(new TurnEnding.Stopped(), [Said("hola")], meanwhile: _line.Clear, streamed: [Streamed(new TextContent("Once upon "))]);

        _line.ShouldBeEmpty();
    }

    // Another writer may have added to the line while it ran: a schedule's group delivers into the conversation the
    // person types in. The stopped words are on their page all the same, so they go after what was added.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoppedTurn_WhoseLineAnotherAddedToMeanwhile_IsKeptAfterIt(bool keptBeforeNames)
    {
        _line.AddRange(keptBeforeNames
            ? [Said("earlier"), new ChatMessage(ChatRole.Assistant, "answered")]
            : [Named(ChatRole.User, "earlier", "u0"), Named(ChatRole.Assistant, "answered", "a0")]);

        Take(
            new TurnEnding.Stopped(), [Said("hola")], meanwhile: () => _line.Add(Named(ChatRole.Assistant, "the oven is on", "f1")),
            streamed: [Streamed(new TextContent("Once upon "))]);

        _line.Select(m => (m.Text, m.IsInterrupted())).ShouldBe(
            [("earlier", false), ("answered", false), ("the oven is on", false), ("hola", false), ("Once upon ", true)]);
    }

    // Removed and begun anew by another meanwhile: as long as it was, and another line.
    [Fact]
    public void AStoppedTurn_WhoseLineIsAnotherByNow_IsNotKept()
    {
        Take(Answered("answered"), Said("earlier"));

        Take(new TurnEnding.Stopped(), [Said("hola")], meanwhile: () =>
        {
            _line.Clear();
            _line.AddRange([Named(ChatRole.User, "anew", "u9"), Named(ChatRole.Assistant, "yes", "a9"), Named(ChatRole.User, "go on", "u10")]);
        });

        _line.Select(m => m.Text).ShouldBe(["anew", "yes", "go on"]);
    }

    // What its group let go of: a message a stop handed back, which would be the person's twice, and a
    // conversation a clear discarded, which it would bring back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATurnItsGroupLetGoOf_IsNotKept_AndSaysWhy(bool handedBack)
    {
        TurnEnding ending = handedBack ? new TurnEnding.HandedBack() : new TurnEnding.Cleared();

        new TurnOnLine([], [Said("hola")]).End(ending, [], [], _at).ShouldBeOfType<TurnNotKept>().Why
            .ShouldBe(handedBack ? "its message was handed back" : "its conversation was cleared");
    }

    // Messages no run took, which their group keeps: with no line read, they go after whatever is there.
    [Fact]
    public void MessagesNoRunTook_AreKeptAsATurnThatEndedSo()
    {
        var stopped = new TurnOnLine([], [Said("and in red"), Said("and in blue")])
            .End(new TurnEnding.Stopped(), [], [], _at).ShouldBeOfType<TurnKept>();
        var failed = new TurnOnLine([], [Said("and in red"), Said("and in blue")])
            .End(new TurnEnding.Failed(Refusal), [], [], _at).ShouldBeOfType<TurnKept>();

        stopped.Drop.ShouldBe(0);
        stopped.Append.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("and in red", false), ("and in blue", false)]);
        failed.Append.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("and in red", true), ("and in blue", true), (Refusal, true)]);
        failed.Append[^1].GetTimestamp().ShouldBe(_at);
        stopped.Append.Concat(failed.Append).ShouldAllBe(m => m.GetEntryId() != null);
    }

    // A reply that ran out of room to say more is cut off as surely as a stopped one, and is marked so.
    [Theory]
    [InlineData("length", true)]
    [InlineData("stop", false)]
    public void AReplyEndedByTheOutputLimit_IsMarkedInterrupted(string reason, bool interrupted)
    {
        Take(
            Answered("Once upon"), Said("hola"),
            Streamed(new TextContent("Once upon")),
            new AgentResponseUpdate(new ChatResponseUpdate { FinishReason = new ChatFinishReason(reason), MessageId = "m1" }));

        _line.Select(m => (m.Text, m.IsInterrupted())).ShouldBe([("hola", false), ("Once upon", interrupted)]);
    }
}