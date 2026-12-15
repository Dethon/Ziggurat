using Domain.Conversations;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// Continue carries on a turn that was cut off. The model is sent the conversation as it stands and
// picks it up where it stopped; Continue's own ask is words for it only where the conversation
// ends on the reply's own cut-off words, which a model cannot be handed to finish (Claude refuses a
// request ending on the assistant's message).
public class ContinuationTests
{
    [Fact]
    public void CanCarryOn_AReplyCutOffMidAnswer()
    {
        Continuation.CanCarryOn([Person("tell me"), Interrupted(Says("Once upon"))]).ShouldBeTrue();
    }

    // Stopped while it worked, before a word of its answer: the rounds that finished are kept, and
    // the last of what was kept says the turn was cut.
    [Fact]
    public void CanCarryOn_ATurnStoppedBetweenItsToolCalls()
    {
        Continuation.CanCarryOn([Person("look it up"), Calls("c1"), Interrupted(Result("c1"))]).ShouldBeTrue();
    }

    // Stopped before anything of it was kept — as its first call ran, or before the model said a
    // thing — the conversation ends on the person's own message: carried on, it is answered.
    [Fact]
    public void CanCarryOn_APersonsMessageNothingAnswered()
    {
        Continuation.CanCarryOn([Person("first"), Says("ok"), Person("second")]).ShouldBeTrue();
        Continuation.CanCarryOn([Person("first"), Says("ok"), Person("second"), Ask()]).ShouldBeTrue();
    }

    // A summary asked for is the host's to give, not a message for a model to answer.
    [Fact]
    public void CanCarryOn_NotASummaryAskedForAndNotGiven()
    {
        var ask = Person("/compact");
        ask.MarkCompaction();

        Continuation.CanCarryOn([Person("first"), Says("ok"), ask]).ShouldBeFalse();
    }

    // A reply that ended on its calls' results without the mark was not stopped: a call turned
    // down ends a turn so, and a steer cuts one so.
    [Fact]
    public void CanCarryOn_NotATurnThatEndedOnItsResultsUnmarked()
    {
        Continuation.CanCarryOn([Person("look it up"), Calls("c1"), Result("c1")]).ShouldBeFalse();
    }

    [Fact]
    public void CanCarryOn_NotAReplyThatEnded()
    {
        Continuation.CanCarryOn([Person("look it up"), Calls("c1"), Result("c1"), Says("found it")]).ShouldBeFalse();
    }

    [Fact]
    public void CanCarryOn_NotAnEmptyConversation()
    {
        Continuation.CanCarryOn([]).ShouldBeFalse();
    }

    // A failed turn has its Retry, which answers it again in its place.
    [Fact]
    public void CanCarryOn_NotAFailedTurn()
    {
        var asked = Person("tell me");
        asked.MarkFailedTurn();
        var told = Says("The model could not be reached.");
        told.MarkFailedTurn();

        Continuation.CanCarryOn([asked, told]).ShouldBeFalse();
        Continuation.CanCarryOn([Person("before"), Interrupted(Says("Once upon")), asked, told]).ShouldBeFalse();
    }

    // A Continue that failed carried nothing on: the reply is still cut off, for the next to carry on.
    [Fact]
    public void CanCarryOn_AReplyWhoseContinueFailed()
    {
        var ask = Ask();
        ask.MarkFailedTurn();
        var told = Says("The model could not be reached.");
        told.MarkFailedTurn();

        Continuation.CanCarryOn([Person("tell me"), Interrupted(Says("Once upon")), ask, told]).ShouldBeTrue();
    }

    // What a Continue went on to say ended the reply it carried on.
    [Fact]
    public void CanCarryOn_NotAReplyAContinueFinished()
    {
        Continuation.CanCarryOn([Person("tell me"), Interrupted(Says("Once upon")), Ask(), Says(" a time.")]).ShouldBeFalse();
        Continuation.CanCarryOn(
            [Person("look"), Calls("c1"), Interrupted(Result("c1")), Ask(), Calls("c2"), Result("c2"), Says("found")]).ShouldBeFalse();
    }

    // A Continue stopped in its turn — before it said anything, or further on — leaves the turn cut off.
    [Fact]
    public void CanCarryOn_AContinueThatWasItselfStopped()
    {
        Continuation.CanCarryOn([Person("tell me"), Interrupted(Says("Once upon")), Ask()]).ShouldBeTrue();
        Continuation.CanCarryOn(
            [Person("tell me"), Interrupted(Says("Once upon")), Ask(), Interrupted(Says(" a time"))]).ShouldBeTrue();
        Continuation.CanCarryOn(
            [Person("look"), Calls("c1"), Interrupted(Result("c1")), Ask(), Calls("c2"), Interrupted(Result("c2"))]).ShouldBeTrue();
    }

    // The reply's words were whole and its later calls finished before the stop: kept before this
    // change with the mark on the words.
    [Fact]
    public void CanCarryOn_AStoppedTurnMarkedOnItsLastWords()
    {
        Continuation.CanCarryOn(
            [Person("look"), Interrupted(SaysAndCalls("Let me look.", "c1")), Result("c1"), Calls("c2"), Result("c2")]).ShouldBeTrue();
    }

    [Fact]
    public void CutOff_NamesTheMessageEachTurnWasCutOffAt()
    {
        var (story, rest) = (Interrupted(Says("Once upon")), Interrupted(Says(" a time")));
        var result = Interrupted(Result("c1"));
        var carriedOn = Interrupted(Says("Let me"));

        Continuation.CutOff(
            [
                Person("tell me"), story, Ask(), rest,
                Person("look"), Calls("c1"), result,
                Person("again"), carriedOn, Ask(), Says(" look.")
            ]).ShouldBe([rest, result], ignoreOrder: true);
    }

    // A message nothing answered is where its turn was cut off only while the conversation ends on
    // it: followed by another message, the two went in together or the next was answered.
    [Fact]
    public void CutOff_NamesAnUnansweredMessage_OnlyWhereTheConversationEndsOnIt()
    {
        var (first, second) = (Person("first"), Person("second"));

        Continuation.CutOff([first, second]).ShouldBe([second]);
        Continuation.CutOff([first, second, Says("both")]).ShouldBeEmpty();
    }

    [Fact]
    public void AsRead_AConversationWithNoContinue_IsItself()
    {
        IReadOnlyList<ChatMessage> line = [Person("tell me"), Says("Once upon a time.")];

        Continuation.AsRead(line).ShouldBe(line);
    }

    // The tool results are the last thing in it: any model carries on from them, asked nothing.
    [Fact]
    public void AsRead_AfterToolResults_TheAskIsNotRead()
    {
        var (person, calls, result) = (Person("look it up"), Calls("c1"), Interrupted(Result("c1")));

        Continuation.AsRead([person, calls, result, Ask()]).ShouldBe([person, calls, result]);
    }

    // The person's message is still to be answered: the model answers it.
    [Fact]
    public void AsRead_AfterThePersonsOwnMessage_TheAskIsNotRead()
    {
        var person = Person("tell me");

        Continuation.AsRead([person, Ask()]).ShouldBe([person]);
    }

    [Fact]
    public void AsRead_AfterTheRepliesCutOffWords_TheAskIsRead()
    {
        IReadOnlyList<ChatMessage> line = [Person("tell me"), Interrupted(Says("Once upon")), Ask()];

        Continuation.AsRead(line).ShouldBe(line);
    }

    // Every later request reads the turn as the one that carried it on did: the same prefix, so the
    // same cached prompt, through the turn's own tool rounds and in every turn after.
    [Fact]
    public void AsRead_AnAskAlreadyAnswered_IsReadAsItWasWhenItWasAsked()
    {
        var (person, calls, result) = (Person("look it up"), Calls("c1"), Interrupted(Result("c1")));
        var (more, moreResult, found) = (Calls("c2"), Result("c2"), Says("found it"));
        var (story, ask, rest) = (Interrupted(Says("Once upon")), Ask(), Says(" a time."));
        var next = Person("and then?");

        Continuation.AsRead([person, calls, result, Ask(), more, moreResult, found, next, story, ask, rest])
            .ShouldBe([person, calls, result, more, moreResult, found, next, story, ask, rest]);
    }

    private static ChatMessage Person(string text) => new(ChatRole.User, text);

    private static ChatMessage Says(string text) => new(ChatRole.Assistant, text);

    private static ChatMessage Calls(string callId) =>
        new(ChatRole.Assistant, [new FunctionCallContent(callId, "search")]);

    private static ChatMessage SaysAndCalls(string text, string callId) =>
        new(ChatRole.Assistant, [new TextContent(text), new FunctionCallContent(callId, "search")]);

    private static ChatMessage Result(string callId) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, "done")]);

    private static ChatMessage Interrupted(ChatMessage message)
    {
        message.MarkInterrupted();
        return message;
    }

    private static ChatMessage Ask()
    {
        var ask = new ChatMessage(ChatRole.User, Continuation.Instruction);
        ask.MarkContinuation();
        return ask;
    }
}