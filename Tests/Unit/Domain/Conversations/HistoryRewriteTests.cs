using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// A conversation is the line the model and every page read, plus, for each place it branched, the
// versions put aside there. Rewriting it is a pure step from one to the next.
public class HistoryRewriteTests
{
    private static readonly DateTimeOffset _now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PutAside_KeepsTheTailAsAVersionOfItsSlot_AndEndsTheLineThere()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));

        var after = Apply(history, new PutAside("u1", "a1"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1"]);
        var slot = after.Versions["u1"];
        slot.Inactive.ShouldHaveSingleItem().Messages.Select(m => m.GetEntryId()).ShouldBe(["a1"]);
        slot.ActiveMadeAt.ShouldBe(_now);
    }

    [Fact]
    public void PutAside_FromTheRoot_PutsTheWholeLineAside()
    {
        var after = Apply(Line(("u1", "user"), ("a1", "assistant")), new PutAside(null, "a1"));

        after.Messages.ShouldBeEmpty();
        after.Versions[HistoryRewrite.Root].Inactive.ShouldHaveSingleItem().Messages.Count.ShouldBe(2);
    }

    [Fact]
    public void SwitchVersion_SwapsTheActiveTailWithTheOneChosen()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));
        var aside = Apply(history, new PutAside("u1", "a1"));
        var rerolled = aside with { Messages = [.. aside.Messages, Message("a2", "assistant")] };

        var after = Apply(rerolled, new SwitchVersion("u1", 0, "a2"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a1"]);
        after.Versions["u1"].Inactive.ShouldHaveSingleItem().Messages.Select(m => m.GetEntryId()).ShouldBe(["a2"]);
        after.PositionAt("u1").ShouldBe(new VersionPosition(0, 2));
    }

    // Versions further down a line put aside come back with it, since they are kept by the entries
    // they follow, which only that line holds.
    [Fact]
    public void ANestedSlot_ComesBackWithTheLineItWasIn()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"), ("u2", "user"), ("a2", "assistant"));
        var nested = Apply(history, new PutAside("u2", "a2"));
        nested = nested with { Messages = [.. nested.Messages, Message("a2b", "assistant")] };
        var outer = Apply(nested, new PutAside("u1", "a2b"));
        outer = outer with { Messages = [.. outer.Messages, Message("a1b", "assistant")] };

        var back = Apply(outer, new SwitchVersion("u1", 0, "a1b"));

        back.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a1", "u2", "a2b"]);
        back.Versions["u2"].Inactive.ShouldHaveSingleItem().Messages.Single().GetEntryId().ShouldBe("a2");
    }

    [Fact]
    public void CutFrom_RemovesTheMessageAndEverythingAfterIt()
    {
        var after = Apply(Line(("u1", "user"), ("a1", "assistant"), ("u2", "user"), ("a2", "assistant")),
            new CutFrom("u2", "a2"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a1"]);
    }

    // Deleting the version shown keeps the slot's others, and shows the newest of them.
    [Fact]
    public void CutFrom_InASlotWithOtherVersions_ShowsTheNewestRemaining()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));
        var once = Apply(history, new PutAside("u1", "a1"), _now);
        once = once with { Messages = [.. once.Messages, Message("a2", "assistant")] };
        var twice = Apply(once, new PutAside("u1", "a2"), _now.AddMinutes(1));
        twice = twice with { Messages = [.. twice.Messages, Message("a3", "assistant")] };

        var after = Apply(twice, new CutFrom("a3", "a3"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a2"]);
        after.Versions["u1"].Inactive.ShouldHaveSingleItem().Messages.Single().GetEntryId().ShouldBe("a1");
        after.PositionAt("u1").ShouldBe(new VersionPosition(1, 2));
    }

    [Fact]
    public void CutFrom_TakesTheVersionsNestedInWhatItRemoves()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"), ("u2", "user"), ("a2", "assistant"));
        var nested = Apply(history, new PutAside("u2", "a2"));
        nested = nested with { Messages = [.. nested.Messages, Message("a2b", "assistant")] };
        var outer = Apply(nested, new PutAside("u1", "a2b"));

        var after = Apply(outer, new SwitchVersion("u1", 0, "u1"));
        after = Apply(after, new CutFrom("a1", "a2b"));

        after.Versions.ShouldBeEmpty();
        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1"]);
    }

    // A reply is drawn as one bubble over every message of its turn, its tool calls among them, so
    // deleting it takes them all, back to the person's message before it.
    [Fact]
    public void CutFrom_AReply_TakesItsWholeTurn()
    {
        var history = Line(("u1", "user"), ("call", "assistant"), ("result", "tool"), ("a1", "assistant"));

        var after = Apply(history, new CutFrom("a1", "a1"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1"]);
    }

    // What left the conversation and is held nowhere else, so its file can go with it.
    [Fact]
    public void ARewrite_NamesTheAttachmentsNothingHoldsAnyMore()
    {
        var kept = Message("u1", "user");
        kept.SetAttachments([Attachment("c/kept"), Attachment("c/both")]);
        var dropped = Message("u2", "user");
        dropped.SetAttachments([Attachment("c/gone"), Attachment("c/both")]);
        var history = new ConversationHistory([kept, Message("a1", "assistant"), dropped, Message("a2", "assistant")],
            new Dictionary<string, SlotVersions>());

        var outcome = HistoryRewrite.Apply(history, new CutFrom("u2", "a2"), _now).ShouldBeOfType<Rewritten>();

        outcome.AttachmentsNoLongerHeld().ShouldBe(["c/gone"]);
    }

    // A version put aside still holds its files.
    [Fact]
    public void AnAttachmentInAVersionPutAside_IsStillHeld()
    {
        var withFile = Message("u2", "user");
        withFile.SetAttachments([Attachment("c/photo")]);
        var history = new ConversationHistory([Message("u1", "user"), Message("a1", "assistant"), withFile],
            new Dictionary<string, SlotVersions>());

        var outcome = HistoryRewrite.Apply(history, new PutAside("a1", "u2"), _now).ShouldBeOfType<Rewritten>();

        outcome.AttachmentsNoLongerHeld().ShouldBeEmpty();
    }

    // Edit and re-run: the person's message and what followed become a version of the slot before it,
    // and the line ends there for the edited words to be sent.
    [Fact]
    public void PutAsideFrom_APersonsMessage_KeepsItAndItsTailAsAVersionOfTheSlotBeforeIt()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"), ("u2", "user"), ("a2", "assistant"));

        var after = Apply(history, new PutAsideFrom("u2", "a2"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a1"]);
        after.Versions["a1"].Inactive.Single().Messages.Select(m => m.GetEntryId()).ShouldBe(["u2", "a2"]);
    }

    // The wall clock is not monotonic: a host that set its clock back a second between a reply and its
    // reroll dated the reply after the moment it was put aside, and the slot then sorted the reroll's
    // new version first, 1/2 where it is 2/2. What was put aside always comes before what replaces it.
    [Fact]
    public void PutAsideReply_OfAReplyDatedAfterTheRerollByAClockSetBack_StillComesBeforeWhatReplacesIt()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));
        history.Messages[1].SetTimestamp(_now.AddSeconds(1.3));

        var after = Apply(history, new PutAsideReply("u1", "a1"), _now);
        after = after with { Messages = [.. after.Messages, Message("a2", "assistant")] };

        after.PositionAt("u1").ShouldBe(new VersionPosition(1, 2));
    }

    [Fact]
    public void PutAsideReply_ToAServicesTurn_IsNotRunAgain()
    {
        var fire = Message("fire", "user");
        fire.SetSenderId(ServiceSenders.Scheduler);
        var history = new ConversationHistory([fire, Message("a1", "assistant")], new Dictionary<string, SlotVersions>());

        HistoryRewrite.Apply(history, new PutAsideReply("fire", "a1"), _now)
            .ShouldBeOfType<RewriteRefused>().Reason.ShouldBe(RewriteRefusal.NotRerunnable);
    }

    // Only a person's own words are run again: a reply is not a message anyone sent, and a turn a
    // service started acts for whoever its delegation names, which a page cannot be.
    [Theory]
    [InlineData("a1")]
    [InlineData("fire")]
    public void PutAsideFrom_AnythingButAPersonsMessage_IsNotRunAgain(string entryId)
    {
        var fire = Message("fire", "user");
        fire.SetSenderId(ServiceSenders.Scheduler);
        var history = new ConversationHistory(
            [Message("u1", "user"), Message("a1", "assistant"), fire, Message("a2", "assistant")],
            new Dictionary<string, SlotVersions>());

        HistoryRewrite.Apply(history, new PutAsideFrom(entryId, "a2"), _now)
            .ShouldBeOfType<RewriteRefused>().Reason.ShouldBe(RewriteRefusal.NotRerunnable);
    }

    // A message corrected in place: the old one and what followed it are a version of the slot before
    // it, and the line goes on from the corrected message with what followed copied under new names.
    [Fact]
    public void EditInPlace_APersonsMessage_KeepsTheOldLineAsAVersion_AndCopiesWhatFollowed()
    {
        var original = Message("u1", "user");
        original.SetTimestamp(_now.AddHours(-1));
        var history = new ConversationHistory([original, Message("a1", "assistant")], new Dictionary<string, SlotVersions>());

        var after = Apply(history, new EditInPlace("u1", "corrected", "a1"));

        after.Messages.Select(m => (m.Role.Value, m.Text)).ShouldBe([("user", "corrected"), ("assistant", "a1")]);
        after.Messages.Select(m => m.GetEntryId()).ShouldNotContain("u1");
        after.Messages.Select(m => m.GetEntryId()).ShouldNotContain("a1");
        after.Messages[0].GetTimestamp().ShouldBe(_now.AddHours(-1));
        after.Versions[HistoryRewrite.Root].Inactive.Single().Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a1"]);
        after.PositionAt(HistoryRewrite.Root).ShouldBe(new VersionPosition(1, 2));
    }

    // A reply is one bubble over its turn: its corrected text is the turn's last word, the tool calls
    // and their results stay paired, and what the model said along the way goes.
    [Fact]
    public void EditInPlace_AReply_PutsTheTextInItsLastMessage_AndKeepsItsToolCalls()
    {
        var thinking = new ChatMessage(ChatRole.Assistant,
            [new TextContent("let me look"), new FunctionCallContent("c1", "lookup")]);
        thinking.SetEntryId("a0");
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "found")]);
        result.SetEntryId("t0");
        var history = new ConversationHistory(
            [Message("u1", "user"), thinking, result, Message("a1", "assistant"), Message("u2", "user")],
            new Dictionary<string, SlotVersions>());

        var after = Apply(history, new EditInPlace("a1", "the right answer", "u2"));

        after.Messages.Select(m => m.Role.Value).ShouldBe(["user", "assistant", "tool", "assistant", "user"]);
        after.Messages[1].Contents.OfType<TextContent>().ShouldBeEmpty();
        after.Messages[1].Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem();
        after.Messages[3].Text.ShouldBe("the right answer");
        after.Messages[4].Text.ShouldBe("u2");
        after.Versions["u1"].Inactive.Single().Messages.Count.ShouldBe(4);
    }

    // The error a reply ended on is no word of it: the person corrected what they read above it, and the model never
    // reads the error, so a correction written into it was lost to both.
    [Fact]
    public void EditInPlace_AReplyThatFailedHalfway_CorrectsItsWords_AndLeavesTheErrorAfterThem()
    {
        var error = Message("e1", "assistant");
        error.MarkFailedTurn();

        var after = Apply(Of(Message("u1", "user"), Message("a1", "assistant"), error), new EditInPlace("a1", "corrected", "e1"));

        after.Messages.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("u1", false), ("corrected", false), ("e1", true)]);
    }

    // The person went on without retrying: what they were told then is still no word of the assistant's, whatever is
    // rewritten on the line, nor are the words it answered ones the model was given.
    [Theory]
    [InlineData("a1", "u1 corrected e1! u2! e2! u3 a3")]
    [InlineData("a3", "u1 a1 e1! u2! e2! u3 corrected")]
    public void EditInPlace_AfterTheLineWentOnFromAFailedTurn_LeavesItFailed(string edited, string line)
    {
        var history = Of(
            Message("u1", "user"), Message("a1", "assistant"), Message("e1", "assistant"), Message("u2", "user"), Message("e2", "assistant"),
            Message("u3", "user"), Message("a3", "assistant"));
        new[] { 2, 3, 4 }.ToList().ForEach(at => history.Messages[at].MarkFailedTurn());

        var after = Apply(history, new EditInPlace(edited, "corrected", "a3"));

        string.Join(' ', after.Messages.Select(m => m.Text + (m.IsFailedTurn() ? "!" : ""))).ShouldBe(line);
    }

    // Gone on from an earlier step, the reply ends on that step's results, cut off there as a stopped one is, so a
    // Continue picks it up. A round is one step of the model's: its other calls and their results stay with it.
    [Theory]
    [InlineData("c1")]
    [InlineData("c2")]
    public void PutAsideAfterCall_KeepsWhatCameAfterItsRoundAsAVersion_AndLeavesTheReplyCutOff(string callId)
    {
        var history = Of(Message("u1", "user"), Calls("a1", "c1", "c2"), Results("t1", "c1"), Results("t2", "c2"),
            Calls("a2", "c3"), Results("t3", "c3"), Message("a3", "assistant"));

        var after = Apply(history, new PutAsideAfterCall("a3", callId, "a3"));

        Ids(after.Messages).ShouldBe(["u1", "a1", "t1", "t2"]);
        Ids(after.Versions["t2"].Inactive.ShouldHaveSingleItem().Messages).ShouldBe(["a2", "t3", "a3"]);
        Continuation.CanCarryOn(after.Messages).ShouldBeTrue();
        Continuation.CanCarryOn(history.Messages).ShouldBeFalse();

        Ids(Apply(after, new SwitchVersion("t2", 0, "t2")).Messages).ShouldBe(Ids(history.Messages));
    }

    // The mark goes where the page says a stopped reply was: on its last words, where it said any.
    [Fact]
    public void PutAsideAfterCall_InAReplyThatHadSpoken_MarksItsLastWords()
    {
        var history = Of(Message("u1", "user"), Message("a1", "assistant"), Calls("a2", "c1"), Results("t1", "c1"),
            Message("a3", "assistant"));

        var after = Apply(history, new PutAsideAfterCall("a3", "c1", "a3"));

        Ids(after.Messages.Where(m => m.IsInterrupted())).ShouldBe(["a1"]);
        Continuation.CanCarryOn(after.Messages).ShouldBeTrue();
        history.Messages.ShouldAllBe(m => !m.IsInterrupted());
    }

    // Carried on and failed again: the failed Continue is no version, and what came after the step still is one.
    [Fact]
    public void PutAsideAfterCall_OfAReplyThatFailed_LeavesTheFailureOut()
    {
        var ask = Message("ask", "user");
        ask.MarkContinuation();
        ask.MarkFailedTurn();
        var error = Message("err", "assistant");
        error.MarkFailedTurn();
        var history = Of(Message("u1", "user"), Calls("a1", "c1"), Results("t1", "c1"), Calls("a2", "c2"), Results("t2", "c2"), ask, error);

        var after = Apply(history, new PutAsideAfterCall("t2", "c1", "err"));

        Ids(after.Messages).ShouldBe(["u1", "a1", "t1"]);
        Ids(after.Versions["t1"].Inactive.ShouldHaveSingleItem().Messages).ShouldBe(["a2", "t2"]);

        // Its last step has nothing after it but the failure.
        var last = Apply(history, new PutAsideAfterCall("t2", "c2", "err"));
        Ids(last.Messages).ShouldBe(["u1", "a1", "t1", "a2", "t2"]);
        last.Versions.ShouldBeEmpty();
        Continuation.CanCarryOn(last.Messages).ShouldBeTrue();
    }

    // Some providers name their calls the same in every turn.
    [Fact]
    public void PutAsideAfterCall_FindsTheCallInTheReplyNamed()
    {
        var history = Of(Message("u1", "user"), Calls("a1", "c1"), Results("t1", "c1"), Message("a2", "assistant"),
            Message("u2", "user"), Calls("a3", "c1"), Results("t2", "c1"), Message("a4", "assistant"));

        Ids(Apply(history, new PutAsideAfterCall("a2", "c1", "a4")).Messages).ShouldBe(["u1", "a1", "t1"]);
        Ids(Apply(history, new PutAsideAfterCall("a4", "c1", "a4")).Messages).ShouldBe(["u1", "a1", "t1", "a2", "u2", "a3", "t2"]);
    }

    [Fact]
    public void PutAsideAfterCall_WithNoAnswerOnTheLine_OrInAServicesTurn_IsRefused()
    {
        var fired = Message("u1", "user");
        fired.SetSenderId(ServiceSenders.Scheduler);
        var history = Of(fired, Calls("a1", "c1"), Results("t1", "c1"), Message("a2", "assistant"));

        Refused(history, new PutAsideAfterCall("a2", "c1", "a2")).ShouldBe(RewriteRefusal.NotRerunnable);
        Refused(history, new PutAsideAfterCall("a2", "gone", "a2")).ShouldBe(RewriteRefusal.NotFound);
        Refused(history, new PutAsideAfterCall("gone", "c1", "a2")).ShouldBe(RewriteRefusal.NotFound);
    }

    // A failed turn is replaced by its retry, never kept: it is no version of anything.
    [Fact]
    public void AFailedTurn_PutAside_IsNoVersion()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));
        history.Messages[1].MarkFailedTurn();

        var after = Apply(history, new PutAsideReply("u1", "a1"));

        after.Versions.ShouldNotContainKey("u1");
    }

    // A reroll failed, its error deleted: the earlier reply comes back under the message, which is
    // no failed turn any more, so the model reads both again.
    [Fact]
    public void DeletingAFailedRerollsError_BringsTheOldReplyBack_UnderAMessageNoLongerFailed()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));
        var aside = Apply(history, new PutAsideReply("u1", "a1"));
        var failed = Message("u1", "user");
        failed.MarkFailedTurn();
        var error = Message("err", "assistant");
        error.MarkFailedTurn();
        aside = aside with { Messages = [failed, error] };

        var after = Apply(aside, new CutFrom("err", "err"));

        after.Messages.Select(m => (m.GetEntryId(), m.IsFailedTurn())).ShouldBe([("u1", false), ("a1", false)]);
    }

    // An ordinary failed turn's error deleted: what the person said stays, as a message the model reads.
    [Fact]
    public void DeletingAFailedTurnsError_LeavesThePersonsMessageForTheModel()
    {
        var history = Line(("u0", "user"), ("a0", "assistant"), ("u1", "user"), ("err", "assistant"));
        history.Messages[2].MarkFailedTurn();
        history.Messages[3].MarkFailedTurn();

        var after = Apply(history, new CutFrom("err", "err"));

        after.Messages.Select(m => (m.GetEntryId(), m.IsFailedTurn())).ShouldBe([("u0", false), ("a0", false), ("u1", false)]);
    }

    // A Continue that failed is a bubble of its own under the reply it carried on: deleting it leaves that reply, which
    // can be carried on again. One gone on from an earlier step shows the version it was to replace.
    [Fact]
    public void DeletingAFailedContinuesError_LeavesTheReplyItCarriedOn()
    {
        var ask = Message("ask", "user");
        ask.MarkContinuation();
        ask.MarkFailedTurn();
        var error = Message("err", "assistant");
        error.MarkFailedTurn();
        var cut = Message("a1", "assistant");
        cut.MarkInterrupted();

        var after = Apply(Of(Message("u1", "user"), cut, ask, error), new CutFrom("err", "err"));

        Ids(after.Messages).ShouldBe(["u1", "a1"]);
        Continuation.CanCarryOn(after.Messages).ShouldBeTrue();

        var whole = Of(Message("u1", "user"), Calls("a2", "c1"), Results("t1", "c1"), Message("a3", "assistant"));
        var fromAStep = Apply(whole, new PutAsideAfterCall("a3", "c1", "a3"));
        fromAStep = fromAStep with { Messages = [.. fromAStep.Messages, ask, error] };
        Ids(Apply(fromAStep, new CutFrom("err", "err")).Messages).ShouldBe(Ids(whole.Messages));
    }

    // A line ending on what no page shows — a tool's result a stop left, Continue's hidden ask — is seen
    // by its last shown message, which is all a page can name.
    [Fact]
    public void ALineEndingOnWhatNoPageShows_IsSeenByItsLastShownMessage()
    {
        var call = new ChatMessage(ChatRole.Assistant, [new TextContent("let me look"), new FunctionCallContent("c1", "lookup")]);
        call.SetEntryId("a1");
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "found")]);
        result.SetEntryId("t1");
        var history = new ConversationHistory([Message("u1", "user"), call, result], new Dictionary<string, SlotVersions>());

        var after = Apply(history, new CutFrom("u1", "a1"));

        after.Messages.ShouldBeEmpty();
    }

    // Continue's hidden ask is no person's turn: a continued reply is one reply to the turn's boundaries.
    [Fact]
    public void AContinuedReply_IsOneReply_ToEveryRewrite()
    {
        var cut = Message("a1", "assistant");
        var ask = Message("ask", "user");
        ask.MarkContinuation();
        var history = new ConversationHistory(
            [Message("u1", "user"), cut, ask, Message("a2", "assistant")], new Dictionary<string, SlotVersions>());

        Apply(history, new CutFrom("a2", "a2")).Messages.Select(m => m.GetEntryId()).ShouldBe(["u1"]);
        Apply(history, new EditInPlace("a1", "the whole story", "a2")).Messages.Select(m => (m.Role.Value, m.Text))
            .ShouldBe([("user", "u1"), ("assistant", "the whole story")]);
        HistoryFork.Of(history.Messages, "a1")!.Messages.Count.ShouldBe(4);
    }

    // A failed turn is never kept as a version, however the line comes to be put aside.
    [Fact]
    public void SwitchingAwayFromAFailedTurn_KeepsNoVersionOfIt()
    {
        var history = Line(("u1", "user"), ("a1", "assistant"));
        var aside = Apply(history, new PutAsideReply("u1", "a1"));
        var error = Message("err", "assistant");
        error.MarkFailedTurn();
        aside = aside with { Messages = [.. aside.Messages, error] };

        var after = Apply(aside, new SwitchVersion("u1", 0, "err"));

        after.Messages.Select(m => m.GetEntryId()).ShouldBe(["u1", "a1"]);
        after.Versions.ShouldNotContainKey("u1");
    }

    [Fact]
    public void ARewrite_OfALineThatChangedSinceThePageSawIt_IsRefused()
    {
        var outcome = HistoryRewrite.Apply(Line(("u1", "user"), ("a1", "assistant")), new CutFrom("u1", "older"), _now);

        outcome.ShouldBeOfType<RewriteRefused>().Reason.ShouldBe(RewriteRefusal.Changed);
    }

    // The error a page draws as a turn fails has no name there until the conversation is read again, so what it names is
    // the message above. A message that failed is somebody's words, which it has not seen.
    [Fact]
    public void ARewrite_FromAPageThatCannotNameTheErrorItShows_IsMade_ButNotOverAMessageItHasNotSeen()
    {
        ChatMessage failed(string id, string role)
        {
            var message = Message(id, role);
            message.MarkFailedTurn();
            return message;
        }

        var answered = Of(Message("u1", "user"), Message("a1", "assistant"), failed("err", "assistant"));
        Ids(Apply(answered, new PutAsideReply("u1", "a1")).Messages).ShouldBe(["u1"]);

        var askedSince = Of(Message("u1", "user"), Message("a1", "assistant"), failed("u2", "user"), failed("err", "assistant"));
        Refused(askedSince, new PutAsideReply("u1", "a1")).ShouldBe(RewriteRefusal.Changed);
    }

    [Fact]
    public void ARewrite_NamingNoMessageOfTheLine_IsRefused()
    {
        var outcome = HistoryRewrite.Apply(Line(("u1", "user"), ("a1", "assistant")), new CutFrom("gone", "a1"), _now);

        outcome.ShouldBeOfType<RewriteRefused>().Reason.ShouldBe(RewriteRefusal.NotFound);
    }

    // A line kept before entry ids is named by place and words; the rewrite stamps real ids on it,
    // so what it puts aside can be found again.
    [Fact]
    public void ALegacyLine_IsStampedWithEntryIds_AsItIsRewritten()
    {
        var legacy = new ConversationHistory(
            [new ChatMessage(ChatRole.User, "hola"), new ChatMessage(ChatRole.Assistant, "buenas")],
            new Dictionary<string, SlotVersions>());
        var user = HistoryEntries.IdAt(legacy.Messages, 0);
        var last = HistoryEntries.IdAt(legacy.Messages, 1);

        var after = Apply(legacy, new PutAside(user, last));

        var stamped = after.Messages.Single().GetEntryId();
        stamped.ShouldNotBeNull();
        stamped.ShouldNotStartWith("legacy:");
        after.Versions[stamped].Inactive.Single().Messages.Single().GetEntryId().ShouldNotBeNull();
    }

    private static ConversationHistory Apply(ConversationHistory history, HistoryRewrite rewrite, DateTimeOffset? now = null) =>
        HistoryRewrite.Apply(history, rewrite, now ?? _now).ShouldBeOfType<Rewritten>().After;

    private static RewriteRefusal Refused(ConversationHistory history, HistoryRewrite rewrite) =>
        HistoryRewrite.Apply(history, rewrite, _now).ShouldBeOfType<RewriteRefused>().Reason;

    private static ConversationHistory Of(params ChatMessage[] messages) => new(messages, new Dictionary<string, SlotVersions>());

    private static IReadOnlyList<string?> Ids(IEnumerable<ChatMessage> messages) => [.. messages.Select(m => m.GetEntryId())];

    private static ChatMessage Calls(string id, params string[] callIds) =>
        Named(id, new ChatMessage(ChatRole.Assistant, [.. callIds.Select(c => new FunctionCallContent(c, "lookup"))]));

    private static ChatMessage Results(string id, params string[] callIds) =>
        Named(id, new ChatMessage(ChatRole.Tool, [.. callIds.Select(c => new FunctionResultContent(c, "found"))]));

    private static ChatMessage Named(string id, ChatMessage message)
    {
        message.SetEntryId(id);
        return message;
    }

    private static AttachmentReference Attachment(string id) =>
        new() { Id = id, FileName = "f.png", MediaType = "image/png", SizeBytes = 1 };

    private static ConversationHistory Line(params (string Id, string Role)[] messages) =>
        new([.. messages.Select(m => Message(m.Id, m.Role))], new Dictionary<string, SlotVersions>());

    private static ChatMessage Message(string id, string role)
    {
        var message = new ChatMessage(new ChatRole(role), id);
        message.SetEntryId(id);
        return message;
    }
}