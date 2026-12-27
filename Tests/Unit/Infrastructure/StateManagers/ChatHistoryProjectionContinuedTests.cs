using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.StateManagers;

// A turn that was cut off and carried on is drawn as the one reply it is: the page is told which
// message a turn was cut off at, never one a Continue went on from, and which words are the rest of
// the words before them.
public class ChatHistoryProjectionContinuedTests
{
    // Stopped while it worked, before a word: the last result stands for the reply, and says it was cut.
    [Fact]
    public void ATurnStoppedBetweenItsToolCalls_IsCutOffAtTheResultThatStandsForIt()
    {
        var shown = Project(Person("look it up"), Calls("c1"), Interrupted(Result("c1")));

        shown.Select(h => (h.Role, h.IsInterrupted)).ShouldBe([("user", false), ("assistant", true)]);
    }

    // Carried on to its end, it is one reply that ended: what the Continue said follows the calls
    // before it as any reply's words do, and continues no words.
    [Fact]
    public void ATurnStoppedBetweenItsToolCalls_CarriedOnToItsEnd_IsNotCutOff()
    {
        var shown = Project(
            Person("look it up"), Calls("c1"), Interrupted(Result("c1")), Ask(), Calls("c2"), Result("c2"), Says("Found it."));

        shown.Select(h => (h.Content, h.IsInterrupted, h.ContinuesPrevious)).ShouldBe(
            [("look it up", false, false), ("", false, false), ("Found it.", false, false)]);
    }

    // Its words came before the calls it finished. What a Continue says after those calls' results
    // answers them: it is not the rest of the words, which were whole.
    [Fact]
    public void WordsACallFollowed_AreNotCarriedOnByWhatTheContinueSays()
    {
        var shown = Project(
            Person("look it up"), Interrupted(SaysAndCalls("Let me look.", "c1")), Result("c1"), Ask(), Says("Found it."));

        shown.Select(h => (h.Content, h.IsInterrupted, h.ContinuesPrevious)).ShouldBe(
            [("look it up", false, false), ("Let me look.", false, false), ("Found it.", false, false)]);
    }

    // Stopped again while the Continue worked: the turn is cut off at what the Continue last got.
    [Fact]
    public void AContinueStoppedBetweenItsToolCalls_LeavesTheTurnCutOffThere()
    {
        var shown = Project(
            Person("tell me"), Interrupted(Says("Once upon")), Ask(), Calls("c1"), Interrupted(Result("c1")));

        shown.Select(h => (h.Content, h.IsInterrupted)).ShouldBe([("tell me", false), ("Once upon", false), ("", true)]);
    }

    // Failed while it worked, a reply is kept as far as it got like a stopped one, and what the person was told is under
    // it: what it did is the reply's own, cut off there, or its Retry would find nothing to carry on and ask it all again.
    [Fact]
    public void ATurnThatFailedAfterItsToolCalls_IsAReplyCutOffAboveItsError()
    {
        var shown = Project(Person("look it up"), Calls("c1"), Interrupted(Result("c1")), Failed(Says("refused")));

        shown.Select(h => (h.MessageId, h.IsInterrupted, h.IsError, Steps: h.Steps?.Count))
            .ShouldBe([(null, false, false, null), ("m-c1", true, false, 1), (null, false, true, null)]);
    }

    // Asked to answer again from a message, the page says what may be done twice: what a reply called after its last words
    // was named on its error, or on nothing where a stop or a Continue cut it there.
    [Fact]
    public void WhatAReplyCalledAfterItsLastWords_IsNamedOnThem_HoweverTheTurnEnded()
    {
        ChatMessage[][] endings = [[Failed(Says("refused"))], [], [Ask(), Says("Found it.")]];
        foreach (var ending in endings)
        {
            var shown = Project([Person("look it up"), Says("Let me look."), Calls("c1"), Interrupted(Result("c1")), .. ending]);

            shown.Where(h => h.ToolsCalled is not null).Select(h => (h.Content, string.Join(",", h.ToolsCalled!)))
                .ShouldBe([("Let me look.", "search")], $"{ending.Length} more");
        }
    }

    // With words before those calls, what it did after them stays under them.
    [Fact]
    public void ATurnThatFailedAfterItsWordsAndCalls_KeepsThoseCallsUnderItsWords()
    {
        var shown = Project(
            Person("look it up"), Interrupted(SaysAndCalls("Let me look.", "c1")), Result("c1"), Failed(Says("refused")));

        shown.Select(h => (h.Content, h.IsInterrupted, After: h.StepsAfter?.Count, Before: h.Steps?.Count))
            .ShouldBe([("look it up", false, null, null), ("Let me look.", true, 1, null), ("refused", false, null, null)]);
    }

    // A turn that failed whole kept nothing of a reply: what it loaded on the way is no reply to carry on.
    [Fact]
    public void ATurnThatFailedWhole_IsItsMessageAndItsError()
    {
        var shown = Project(Failed(Person("look it up")), Failed(Calls("c1")), Failed(Result("c1")), Failed(Says("refused")));

        shown.Select(h => (h.Content, h.IsInterrupted, h.IsError)).ShouldBe([("look it up", false, false), ("refused", false, true)]);
    }

    // Stopped before anything of it was kept, the turn is cut off at the person's own message, which
    // is where the page says so and offers to carry it on.
    [Fact]
    public void AMessageNothingAnswered_IsWhereItsTurnWasCutOff()
    {
        Project(Person("first"), Says("ok"), Person("second"))
            .Select(h => (h.Content, h.IsInterrupted)).ShouldBe([("first", false), ("ok", false), ("second", true)]);

        Project(Person("first"), Says("ok"), Person("second"), Ask(), Says("answered"))
            .Select(h => (h.Content, h.IsInterrupted, h.ContinuesPrevious))
            .ShouldBe([("first", false, false), ("ok", false, false), ("second", false, false), ("answered", false, false)]);
    }

    // Gone on from one of its steps, a reply branched inside itself: that place is told beside the one the reply itself
    // is a version at, which falls on the same bubble.
    [Fact]
    public void AReplyBranchedAtItsStart_AndAtAStep_NamesBothPlaces()
    {
        var shown = Project(
            new Dictionary<string, SlotVersions> { ["u1"] = Aside("old"), ["t1"] = Aside("a2") },
            Named("u1", Person("look it up")), Named("a1", Calls("c1")), Named("t1", Result("c1")), Named("a3", Says("Found it.")));

        shown[^1].Versions.ShouldBe(new MessageVersions("u1", 1, 2));
        shown[^1].VersionsWithin.ShouldBe([new MessageVersions("t1", 1, 2)]);
    }

    // Cut off at the step and not gone on yet, or gone on and failed: the reply as far as the step is still there, and
    // carries its versions, never a "No reply" line under it.
    [Fact]
    public void AReplyThatEndsAtTheStepItBranchedAt_CarriesTheVersionsItself()
    {
        var versions = new Dictionary<string, SlotVersions> { ["t1"] = Aside("a2") };
        ChatMessage[] cut =
        [
            Named("u1", Person("look it up")), Named("a1", Calls("c1")), Named("t1", Interrupted(Result("c1")))
        ];
        var ask = Ask();
        ask.MarkFailedTurn();
        var error = Named("err", Says("network down"));
        error.MarkFailedTurn();

        foreach (var shown in new[] { Project(versions, cut), Project(versions, [.. cut, ask, error]) })
        {
            shown.ShouldNotContain(h => h.NoReply);
            shown.Where(h => h.VersionsWithin is not null).ShouldHaveSingleItem().EntryId.ShouldBe("t1");
            shown.ShouldAllBe(h => h.Versions == null);
        }
    }

    // A message said after the step instead begins another version of the same place: it is that message's to show.
    [Fact]
    public void AMessageSaidWhereAReplyBranched_CarriesTheVersions()
    {
        var shown = Project(
            new Dictionary<string, SlotVersions> { ["t1"] = Aside("a2") },
            Named("u1", Person("look it up")), Named("a1", Calls("c1")), Named("t1", Interrupted(Result("c1"))),
            Named("u2", Person("never mind")));

        shown[^1].Versions.ShouldBe(new MessageVersions("t1", 1, 2));
        shown.ShouldAllBe(h => h.VersionsWithin == null);
    }

    private static SlotVersions Aside(string id) =>
        new(DateTimeOffset.UnixEpoch.AddDays(1), [new HistoryVersion(DateTimeOffset.UnixEpoch, [Named(id, Says("before"))])]);

    private static ChatMessage Named(string id, ChatMessage message)
    {
        message.SetEntryId(id);
        return message;
    }

    private static IReadOnlyList<ChatHistoryMessage> Project(
        IReadOnlyDictionary<string, SlotVersions> versions, params ChatMessage[] line) =>
        ChatHistoryProjection.Project(new ConversationHistory(line, versions), chatId: 7, threadId: 42);

    private static IReadOnlyList<ChatHistoryMessage> Project(params ChatMessage[] line) =>
        ChatHistoryProjection.Project(
            new ConversationHistory(line, new Dictionary<string, SlotVersions>()), chatId: 7, threadId: 42);

    private static ChatMessage Person(string text) => new(ChatRole.User, text);

    private static ChatMessage Says(string text) => new(ChatRole.Assistant, text);

    private static ChatMessage Calls(string callId) =>
        new(ChatRole.Assistant, [new FunctionCallContent(callId, "search")]) { MessageId = $"m-{callId}" };

    private static ChatMessage SaysAndCalls(string text, string callId) =>
        new(ChatRole.Assistant, [new TextContent(text), new FunctionCallContent(callId, "search")]);

    private static ChatMessage Result(string callId) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, "done")]);

    private static ChatMessage Interrupted(ChatMessage message)
    {
        message.MarkInterrupted();
        return message;
    }

    private static ChatMessage Failed(ChatMessage message)
    {
        message.MarkFailedTurn();
        return message;
    }

    private static ChatMessage Ask()
    {
        var ask = new ChatMessage(ChatRole.User, Continuation.Instruction);
        ask.MarkContinuation();
        return ask;
    }
}