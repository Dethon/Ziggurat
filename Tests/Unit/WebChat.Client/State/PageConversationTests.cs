using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;

namespace Tests.Unit.WebChat.Client.State;

// What the page shows of one conversation, as each thing that can reach it leaves it.
public sealed class PageConversationTests
{
    [Fact]
    public void AMessageSentFromThisPage_IsDrawnAsItsSenders()
    {
        var page = PageConversation.Nothing.Take(MessageSent.Of(new TurnRequest("topic-1", "sent-1", "Hello"), "user-1"));

        var message = page.Messages.ShouldHaveSingleItem();
        message.Role.ShouldBe("user");
        message.Content.ShouldBe("Hello");
        message.SenderId.ShouldBe("user-1");
    }

    [Fact]
    public void AMessageOffTheStream_IsKnownAsThisPagesOwn_ByTheIdItWasSentWith()
    {
        var sent = MessageSent.Of(new TurnRequest("topic-1", "sent-1", "Hello"), "user-1");
        var page = PageConversation.Nothing.Take(sent);

        page.ShowsPersonsMessage(Said("Hello", sent.SentAs)).ShouldBeTrue();
        page.ShowsPersonsMessage(Said("Hello", "unknown-id")).ShouldBeFalse();
    }

    // The words are there already, loaded with the history, and are an earlier message: one this page queued is
    // known by its own id alone, and is drawn when the stream brings it.
    [Fact]
    public void AMessageThisPageQueued_SayingWhatALoadedOneSays_IsNotThatOne()
    {
        var queued = new MessageQueued("topic-1", "sent-1");
        var page = PageConversation.Nothing
            .Take(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "ok", SenderId = "user-1" }]))
            .Take(queued);

        page.ShowsPersonsMessage(Said("ok", queued.SentAs)).ShouldBeFalse();
        page.ShowsPersonsMessage(Said("ok", "another-device")).ShouldBeTrue();
        page.Take(new PersonsMessageStreamed("topic-1", Said("ok", queued.SentAs)))
            .ShowsPersonsMessage(Said("ok", queued.SentAs)).ShouldBeTrue();
    }

    // Sent from over the device's copy, it is drawn by the resume that reads the conversation, and the history holds
    // nothing of a turn still running: what says the same there was said before.
    [Fact]
    public void AMessageThisPageQueued_SayingWhatTheHistorySays_IsDrawnByTheResumeThatReadIt()
    {
        var page = QueuedOverTheDevicesCopy().Take(new ReplyResumed(
            "topic-1", new StreamState(true, [Wire("ok", "sent-1")], "", null, null, Stream: 7), [.. _kept]));

        page.Messages.Select(m => m.Content).ShouldBe(["ok", "Noted.", "ok"]);
    }

    // The history keeps no send's id, so where it holds the turn, the words are the message.
    [Fact]
    public void AMessageThisPageQueued_WhoseTurnTheHistoryHolds_IsNotDrawnAgainByTheResumeThatReadIt()
    {
        var page = QueuedOverTheDevicesCopy().Take(new ReplyResumed(
            "topic-1",
            new StreamState(
                true, [Wire("ok", "sent-1"), new ChatStreamMessage { Content = "Again.", MessageId = "m-2" }], "", null, null, Stream: 7),
            [.. _kept, Kept("user", "ok", "e3"), Kept("assistant", "Again.", "e4", "m-2")]));

        page.Messages.Select(m => m.Content).ShouldBe(["ok", "Noted.", "ok", "Again."]);
    }

    // Joined as its turn is about to start, the page draws it from the stream's state, and the stream brings it next.
    [Fact]
    public void AMessageThisPageQueued_DrawnAsTheStreamsPrompt_IsNotDrawnAgainByItsWire()
    {
        var page = PageConversation.Nothing
            .Take(new MessagesLoaded("topic-1", []))
            .Take(new MessageQueued("topic-1", "sent-1"))
            .Take(new ReplyResumed("topic-1", new StreamState(true, [], "", "ok", "user-1", Stream: 7, CurrentPromptSentAs: "sent-1")))
            .Take(new PersonsMessageStreamed("topic-1", Said("ok", "sent-1")));

        page.Messages.ShouldHaveSingleItem().Content.ShouldBe("ok");
    }

    // A page that holds nothing but the name of a send it queued has still to read the conversation.
    [Fact]
    public void AMessageQueued_DrawsNothing()
    {
        var page = PageConversation.Nothing.Take(new MessageQueued("topic-1", "sent-1"));

        page.IsDrawn.ShouldBeFalse();
        page.IsHeld.ShouldBeFalse();
    }

    // Blank lines a model writes before a call are no words, and the history draws them as nothing: read for
    // words, they waited to be kept for as long as the page asks.
    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    public void ACallUnderBlankLines_WaitsForNothing_OnceTheReplyItLedToIsKept(string before)
    {
        var page = PageConversation.Nothing
            .Take(MessageSent.Of(new TurnRequest("topic-1", "sent-1", "Hello"), "user-1"))
            .Take(new ReplyWritten("topic-1", new ChatMessageModel
            {
                Role = "assistant", Content = before, MessageId = "m1", Tools = [TestTools.Call("c1")]
            }));
        IReadOnlyList<ChatHistoryMessage> kept =
        [
            new(null, "user", "Hello", "user-1", null, EntryId: "u1", SentAs: "sent-1"),
            new("m2", "assistant", "Done.", null, null, EntryId: "e1")
        ];

        page.Take(new EntryIdsLearned("topic-1", kept)).AllItDrewIsKept.ShouldBeFalse("the words the call led to are not here yet");

        var answered = page.Take(new ReplyWritten("topic-1",
            new ChatMessageModel { Role = "assistant", Content = "Done.", MessageId = "m2" }));

        answered.DrewAReplyMissingFrom(kept).ShouldBeFalse();
        answered.Take(new EntryIdsLearned("topic-1", kept)).AllItDrewIsKept.ShouldBeTrue();
    }

    // Two readers of one topic can both carry the same answer, and a wire that said an error can break off
    // with it too.
    // Read before the agent kept it, a turn that failed after its calls looked settled, for an error was drawn last: its
    // Retry then sent the message again, and its tools ran twice. A call that never answered is kept by nobody.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AReplyThatFailedAfterItsCalls_IsWaitedFor_WhereACallOfItAnswered(bool answered, bool settledAtOnce)
    {
        var call = new ToolCallStep { CallId = "c1", Name = "look", Outcome = answered ? ToolCallOutcome.Done : null };
        var page = PageConversation.Nothing.Take(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "go", EntryId = "e1" },
            new ChatMessageModel { Role = "assistant", MessageId = "m1", Tools = [call] },
            new ChatMessageModel { Role = "assistant", Content = "refused", IsError = true }
        ]));
        ChatHistoryMessage asked = new(null, "user", "go", null, null, EntryId: "e1");
        ChatHistoryMessage reply = new("m1", "assistant", "", null, null, EntryId: "e2", IsInterrupted: true);

        page.Take(new EntryIdsLearned("topic-1", [asked])).AllItDrewIsKept.ShouldBe(settledAtOnce);
        page.Take(new EntryIdsLearned("topic-1", [asked, reply])).AllItDrewIsKept.ShouldBeTrue();
    }

    // The history hangs what came after a turn's last words on those words, and names no call after them: named, they are
    // all there is to wait for.
    [Fact]
    public void AReplyThatFailedAfterItsWordsAndACall_WaitsForItsWordsAlone()
    {
        var page = PageConversation.Nothing.Take(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "go", EntryId = "e1" },
            new ChatMessageModel { Role = "assistant", Content = "Let me look.", MessageId = "m1", EntryId = "e2" },
            new ChatMessageModel
            {
                Role = "assistant", MessageId = "m2",
                Tools = [new ToolCallStep { CallId = "c1", Name = "look", Outcome = ToolCallOutcome.Done }]
            },
            new ChatMessageModel { Role = "assistant", Content = "refused", IsError = true }
        ]));

        page.AllItDrewIsKept.ShouldBeTrue();
    }

    [Fact]
    public void AFailureSaidTwice_IsDrawnOnce()
    {
        var page = PageConversation.Nothing
            .Take(MessageSent.Of(new TurnRequest("topic-1", "sent-1", "Hello"), "user-1"))
            .Take(new ReplyFailed("topic-1", "It failed", DateTimeOffset.UnixEpoch))
            .Take(new ReplyFailed("topic-1", "It failed", DateTimeOffset.UnixEpoch.AddSeconds(1)));

        page.Messages.Select(m => (m.Content, m.IsError)).ShouldBe([("Hello", false), ("It failed", true)]);
    }

    // A turn the agent refused is over before its stream could be read, and the history holds why.
    [Fact]
    public void AFailedTurnTheHistoryHolds_ThePageToldNothingOf_IsPutUnderItsMessage_Once()
    {
        var sent = MessageSent.Of(new TurnRequest("topic-1", "sent-1", "Hello"), "user-1");
        var kept = new EntryIdsLearned("topic-1",
        [
            new ChatHistoryMessage(null, "user", "Hello", "user-1", null, EntryId: "u1", SentAs: "sent-1"),
            new ChatHistoryMessage(null, "assistant", "Refused", null, null, IsError: true, EntryId: "e1")
        ], Revision: 0);

        var page = PageConversation.Nothing.Take(sent).Take(kept).Take(kept);

        page.Messages.Select(m => (m.Content, m.IsError)).ShouldBe([("Hello", false), ("Refused", true)]);
    }

    // The history holds a kept reply's calls as its steps, and the wire of its own send brings them again from
    // the first: only a call it does not hold is new.
    [Fact]
    public void AKeptReplysCalls_BroughtAgainByItsWire_AreNotDrawnTwice()
    {
        var kept = new ChatMessageModel
        {
            Role = "assistant", Content = "Done.", MessageId = "m1", EntryId = "e1", IsKept = true,
            Steps = [new TurnStep(Tool: TestTools.Call("c1").Merge(TestTools.Answer("c1")))]
        };
        var page = PageConversation.Nothing.Take(new MessagesLoaded("topic-1", [kept]));

        var again = page.Take(brought(TestTools.Call("c1"))).Take(brought(TestTools.Answer("c1")));
        var more = again.Take(brought(TestTools.Call("c2")));

        again.Messages.ShouldHaveSingleItem().ShouldBeSameAs(kept);
        more.Messages.ShouldHaveSingleItem().Tools!.Select(t => t.CallId).ShouldBe(["c2"]);

        static ReplyWritten brought(ToolCallStep call) =>
            new("topic-1", new ChatMessageModel { Role = "assistant", MessageId = "m1", Tools = [call] });
    }

    private static readonly IReadOnlyList<ChatHistoryMessage> _kept =
        [Kept("user", "ok", "e1"), Kept("assistant", "Noted.", "e2", "m-1")];

    private static PageConversation QueuedOverTheDevicesCopy() => PageConversation.Nothing
        .Take(new ConversationRestored("topic-1", [new ChatMessageModel { Role = "user", Content = "ok", SenderId = "user-1" }]))
        .Take(new MessageQueued("topic-1", "sent-1"));

    private static ChatHistoryMessage Kept(string role, string content, string entryId, string? messageId = null) =>
        new(messageId, role, content, role == "user" ? "user-1" : null, null, EntryId: entryId);

    private static ChatStreamMessage Wire(string words, string sentAs) =>
        new() { Content = words, UserMessage = new UserMessageInfo("user-1", null, null, sentAs) };

    private static ChatMessageModel Said(string words, string sentAs) =>
        new() { Role = "user", Content = words, SenderId = "user-1", CorrelationId = sentAs };
}