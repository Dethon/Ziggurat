using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;
using WebChat.Client.Extensions;
using WebChat.Client.State.Messages;

namespace Tests.Unit.McpChannelSignalR;

// Its page has let go of a queued message by the time its turn is refused, so its words are nobody's composer's to
// take back: they stay in the conversation as a failed turn, as those of a turn the agent refuses do.
public sealed partial class ChatHubQueueTests
{
    private static readonly string _line = new AgentKey(ConversationId, "jack").ToString();

    [Theory]
    [InlineData(TopicRefusals.SignedOut)]
    [InlineData(TopicRefusals.Unvouched)]
    [InlineData(TopicRefusals.NotSent)]
    [InlineData(TopicRefusals.NotLive)]
    public async Task AQueuedMessageRefusedAsItsTurnStarts_IsKeptAsAFailedTurn_BeforeItIsTold(string refusal)
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var photo = await UploadAsync();
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "hola", "c-2", null, [photo])).ShouldBeTrue();
        IReadOnlyList<ChatStreamMessage> saidAsKept = [];
        _lines.Appending = () => saidAsKept = _streamService.GetStreamState(TopicId)!.BufferedMessages;

        GivenItsTurnIsRefused(refusal);
        await FinishTurnAsync("answer one");
        await wire.Ended;

        wire.Said().ShouldBe(["user: first", "agent: answer one", "user: hola", $"error: {refusal}"]);
        _lines.Told.ShouldBe(["failed user: hola", $"failed assistant: {refusal}"]);
        saidAsKept.ShouldContain(m => m.Content == "hola");
        saidAsKept.ShouldNotContain(m => m.Error != null);
        // The same message to a page that reads one after the other: whose it is, when it was said and its files.
        var drawn = wire.Chunks().Single(c => c.Content == "hola");
        var kept = _lines.Line(_line)[0];
        kept.GetAuthorId().ShouldBe(drawn.UserMessage!.SenderId);
        kept.GetSenderId().ShouldBe(drawn.UserMessage.SenderName);
        kept.GetTimestamp().ShouldBe(drawn.UserMessage.Timestamp);
        kept.GetAttachments().ShouldBe([photo]);
        kept.GetSentAs().ShouldBe(drawn.UserMessage.CorrelationId);
        // Retried from the conversation, it must not run a second time for an agent that comes back.
        (await SentSoFarAsync()).ShouldBe(["first"]);
    }

    private void GivenItsTurnIsRefused(string refusal)
    {
        switch (refusal)
        {
            case TopicRefusals.SignedOut:
                _accounts.SignOut("session-2");
                break;
            case TopicRefusals.Unvouched:
                _accounts.FailNext(AccountsAway.Failure());
                break;
            case TopicRefusals.NotSent:
                _accounts.FailNext(new IOException("the answer could not be read"));
                break;
            case TopicRefusals.NotLive:
                _inboxClock.Advance(TimeSpan.FromMinutes(5));
                break;
        }
    }

    // One page followed it, one opened the conversation between its keeping and its telling, one came later.
    [Fact]
    public async Task AQueuedMessageRefused_IsDrawnOnce_ByEveryPageThatReadsItBack()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "hola", "c-2", null)).ShouldBeTrue();
        StreamState? untold = null;
        _lines.Appending = () => untold = _streamService.GetStreamState(TopicId);
        _accounts.SignOut("session-2");
        await FinishTurnAsync("answer one");
        await wire.Ended;

        var drawn = wire.Chunks().Single(c => c.Content == "hola").ToChatMessageModel();
        var told = new ReplyFailed(TopicId, TopicRefusals.SignedOut, DateTimeOffset.UtcNow);
        var kept = ChatHistoryProjection.Project(
            new ConversationHistory(_lines.Line(_line), new Dictionary<string, SlotVersions>()), 7, 42);
        var stayed = PageConversation.Nothing
            .Take(new MessagesLoaded(TopicId, []))
            .Take(new PersonsMessageStreamed(TopicId, drawn))
            .Take(told)
            .Take(new EntryIdsLearned(TopicId, kept, Revision: 0));
        var opened = PageConversation.Nothing.Take(new ReplyResumed(TopicId, untold!, kept)).Take(told);
        var reloaded = PageConversation.Nothing.Take(MessagesLoaded.Of(TopicId, kept));

        foreach (var page in new[] { stayed, opened, reloaded })
        {
            page.Messages.Where(m => m.Content is "hola" || m.IsError).Select(m => (m.SenderId, m.Content, m.IsError))
                .ShouldBe([("marta", "hola", false), (null, TopicRefusals.SignedOut, true)]);
        }
    }

    // A summary asked for is drawn as one, and never offered a Continue.
    [Fact]
    public async Task AQueuedSummaryAskRefused_IsKeptAsTheAskItIs()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "/compact", "c-2", null)).ShouldBeTrue();

        _accounts.SignOut("session-1");
        await FinishTurnAsync("answer one");
        await wire.Ended;

        _lines.Line(_line)[0].IsCompaction().ShouldBeTrue();
    }

    // Each waited in the queue as a message of its own, two people's or two photos sent without a word: the second is
    // no retry of the first.
    [Theory]
    [InlineData("ok", false)]
    [InlineData("", true)]
    public async Task TwoQueuedMessagesOfTheSameWords_BothRefused_AreBothKept(string words, bool withPhotos)
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var luis = HubFor(CallerAs("luis", "session-3"), "Luis");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, words, "c-2", null, withPhotos ? [await UploadAsync()] : null)).ShouldBeTrue();
        (await luis.EnqueueMessage(TopicId, words, "c-3", null, withPhotos ? [await UploadAsync()] : null)).ShouldBeTrue();

        _accounts.SignOut("session-2");
        _accounts.SignOut("session-3");
        await FinishTurnAsync("answer one");
        await wire.Ended;

        _lines.Line(_line).Where(m => m.Role == ChatRole.User).Select(m => (m.GetSenderId(), m.Text, m.IsFailedTurn()))
            .ShouldBe([("Marta", words, true), ("Luis", words, true)]);
    }

    [Fact]
    public async Task ARefusalThatCannotBeKept_IsToldAllTheSame_AndTheQueueGoesOn()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "hola", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();
        _store.Setup(s => s.AppendMessagesAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatMessage>>()))
            .ThrowsAsync(new IOException("the store is down"));

        _accounts.SignOut("session-2");
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("third");
        await FinishTurnAsync("answer three");
        await wire.Ended;

        wire.Said().ShouldBe([
            "user: first", "agent: answer one",
            "user: hola", $"error: {TopicRefusals.SignedOut}",
            "user: third", "agent: answer three"
        ]);
    }

    // Told then, the refusal would end the reply that runs there now.
    [Fact]
    public async Task AStopWhileARefusalIsBeingKept_LeavesTheNextStreamAlone()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "hola", "c-2", null)).ShouldBeTrue();
        var keeping = new HeldAnswer();
        _store.Setup(s => s.GetMessagesAsync(_line)).Returns(async () =>
        {
            await keeping.WaitAsync();
            return [];
        });

        _accounts.SignOut("session-2");
        await FinishTurnAsync("answer one");
        await keeping.Asked.WaitAsync(TimeSpan.FromSeconds(30));
        await fran.CancelTopic(TopicId);
        await wire.Ended;
        var next = Read(fran.SendMessage(TopicId, "next", "c-3", null, null, CancellationToken.None));
        await AgentWasSentAsync("next");
        keeping.Answer();
        await Eventually.Until(() => _lines.Told.Count == 2, "the refused message is kept");
        await Eventually.Settle();
        await FinishTurnAsync("answer next");
        await next.Ended;

        next.Said().ShouldBe(["user: next", "agent: answer next"]);
        _lines.Told.ShouldBe(["failed user: hola", $"failed assistant: {TopicRefusals.SignedOut}"]);
    }
}