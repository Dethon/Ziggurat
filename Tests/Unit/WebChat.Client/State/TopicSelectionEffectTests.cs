using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

public sealed class TopicSelectionEffectTests : IDisposable
{
    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly FakeChatSessionService _sessionService;
    private readonly FakeTopicService _topicService;
    private readonly FakeStreamResumeService _streamResumeService = new();
    private readonly RecordingLogger<TopicSelectionEffect> _logger = new();
    private readonly ToastStore _toastStore;
    private readonly FakeLastVisitStorage _lastVisit = new();
    private readonly FakeChatLiveConnection _liveConnection = new();
    private readonly ConnectionStore _connectionStore;
    private readonly TopicSelectionEffect _effect;

    public TopicSelectionEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _connectionStore = new ConnectionStore(_dispatcher);
        _topicService = new FakeTopicService(_calls);
        _sessionService = new FakeChatSessionService(_calls);

        var pipeline = new MessagePipeline(
            _dispatcher, _messagesStore, new TopicStreams(_dispatcher, _messagesStore),
            NullLogger<MessagePipeline>.Instance);

        _effect = new TopicSelectionEffect(
            _dispatcher,
            _topicsStore,
            _messagesStore,
            _sessionService,
            _topicService,
            _streamResumeService,
            pipeline,
            _lastVisit,
            _liveConnection,
            new PageVisibility(_dispatcher),
            _connectionStore,
            _logger);
    }

    [Fact]
    public async Task HandleSelectTopicAsync_TopicHasNoMessages_StartsTheSessionAndLoadsHistory()
    {
        GivenTopic("topic-1");
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));

        await _effect.HandleSelectTopicAsync("topic-1");

        _calls.Calls.ShouldContain("start-session:topic-1");
        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("hello");
        _streamResumeService.ResumedTopicIds.ShouldBe(["topic-1"]);
    }

    [Fact]
    public async Task HandleSelectTopicAsync_TopicAlreadyHasMessages_DoesNotReloadHistory()
    {
        GivenTopic("topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [Message("m-1", "local")]));
        _calls.Reset();

        await _effect.HandleSelectTopicAsync("topic-1");

        _calls.Calls.ShouldNotContain("history:10:20");
        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("local");
    }

    [Fact]
    public async Task HandleSelectTopicAsync_UnreadMessages_MarksTheTopicAsRead()
    {
        GivenTopic("topic-1", held: 3, read: 1);
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));

        await _effect.HandleSelectTopicAsync("topic-1");

        _topicService.MarkedReadTopicIds.ShouldBe(["topic-1"]);
        _topicsStore.State.Topics.Single().UnreadCount.ShouldBe(0);
    }

    // The row's count is the client's, and the store's is newer: a topic an agent opened (a schedule's
    // fire) arrives holding nothing and is never told what its reply added, so it read as read here,
    // opening it marked nothing, and it came back "2 unread" on the next load.
    [Fact]
    public async Task HandleSelectTopicAsync_NothingUnreadAsTheClientCounts_StillMarksTheStoreRead()
    {
        GivenTopic("topic-1", held: 0, read: 0);
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));

        await _effect.HandleSelectTopicAsync("topic-1");

        _topicService.MarkedReadTopicIds.ShouldBe(["topic-1"]);
        _topicsStore.State.Topics.Single().UnreadCount.ShouldBe(0);
    }

    // A conversation opened where nobody is looking (a tab restored behind another, a phone's app behind
    // another) was read at the hub all the same, which cleared its badge on the person's other devices
    // and now takes its notification from them too. It is read when the page is looked at.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConversationOpenedOnAPageNobodyLooksAt_IsReadOnceThePageIsLookedAt(bool openedHidden)
    {
        GivenTopic("topic-1", held: 3, read: 1);
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));
        _dispatcher.Dispatch<IAction>(openedHidden ? new PageOpenedHidden() : new PageHidden());
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        await _effect.HandleSelectTopicAsync("topic-1");

        _topicService.MarkedReadTopicIds.ShouldBeEmpty();
        _topicsStore.State.Topics.Single().UnreadCount.ShouldBe(2);

        _dispatcher.Dispatch(new PageVisible());

        await Eventually.Until(() => _topicService.MarkedReadTopicIds.Count > 0, "the conversation on screen to be read");
        _topicService.MarkedReadTopicIds.ShouldBe(["topic-1"]);
        _topicsStore.State.Topics.Single().UnreadCount.ShouldBe(0);
    }

    // A phone woken on a conversation draws what was said while it slept, and opens nothing: the hub is
    // told it was read as the connection comes back, or the person's other devices go on counting it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BecomingLiveAgain_ReadsTheConversationOnScreen_OnlyOnAPageLookedAt(bool lookedAt)
    {
        GivenTopic("topic-1", held: 3, read: 1);
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        await Eventually.Until(() => _topicService.MarkedReadTopicIds.Count == 1, "the conversation opened to be read");
        if (!lookedAt)
        {
            _dispatcher.Dispatch(new PageHidden());
        }

        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        if (lookedAt)
        {
            await Eventually.Until(() => _topicService.MarkedReadTopicIds.Count == 2, "the conversation on screen to be read again");
            return;
        }

        await Eventually.Settle();
        _topicService.MarkedReadTopicIds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ThePageLookedAtAgain_ShowingNoConversation_ReadsNothing()
    {
        GivenTopic("topic-1", held: 3, read: 1);

        _dispatcher.Dispatch(new PageVisible());

        await Eventually.Settle();
        _topicService.MarkedReadTopicIds.ShouldBeEmpty();
    }

    // Tapping a conversation is the user's own action, so a session that could not be started
    // says so (ADR-0004) instead of opening an empty thread that answers nothing.
    [Fact]
    public async Task HandleSelectTopicAsync_SessionThatCouldNotBeStarted_RaisesOneToastAndLoadsNothing()
    {
        GivenTopic("topic-1");
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));
        _sessionService.NotLive = true;

        await _effect.HandleSelectTopicAsync("topic-1");

        _toastStore.State.Toasts.Count.ShouldBe(1);
        _messagesStore.State.MessagesByTopic.ShouldNotContainKey("topic-1");
        _streamResumeService.ResumedTopicIds.ShouldBeEmpty();
    }

    // Tapped in the moment a connection is being rebuilt: the tap waits that out once.
    [Fact]
    public async Task HandleSelectTopicAsync_NotLiveUntilTheConnectionIsBack_OpensWithoutAWord()
    {
        GivenTopic("topic-1");
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));
        _sessionService.NotLive = true;
        _liveConnection.EnsureLive = () =>
        {
            _sessionService.NotLive = false;
            return Task.FromResult(true);
        };

        await _effect.HandleSelectTopicAsync("topic-1");

        _toastStore.State.Toasts.ShouldBeEmpty();
        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("hello");
    }

    // A conversation the device kept is drawn at once, and with no connection that is all that
    // happens: it is on screen, so there is nothing to tell the person.
    [Fact]
    public async Task HandleSelectTopicAsync_NotLiveWithAKeptCopy_DrawsItAndSaysNothing()
    {
        GivenTopic("topic-1");
        Keep("topic-1", Message("m-0", "kept"));
        _sessionService.NotLive = true;

        await _effect.HandleSelectTopicAsync("topic-1");

        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("kept");
        _messagesStore.State.RestoredTopics.ShouldContain("topic-1");
        _toastStore.State.Toasts.ShouldBeEmpty();
    }

    // The device's copy is what the page shows until the hub answers, never instead of asking it.
    [Fact]
    public async Task HandleSelectTopicAsync_AKeptCopy_IsReplacedByTheHubsHistory()
    {
        GivenTopic("topic-1");
        _dispatcher.Dispatch(new ConversationRestored("topic-1", [Message("m-0", "kept")]));
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));

        await _effect.HandleSelectTopicAsync("topic-1");

        _calls.Calls.ShouldContain("start-session:topic-1");
        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("hello");
        _messagesStore.State.RestoredTopics.ShouldBeEmpty();
    }

    // What the person sent in the visit the copy is from carries its send's id as well, and is the copy.
    [Fact]
    public async Task HandleSelectTopicAsync_AKeptCopyHoldingWhatWasSentThen_IsReplacedByTheHubsHistory()
    {
        GivenTopic("topic-1");
        var sentThen = Message("m-0", "kept") with { Role = "user", CorrelationId = "sent-then" };
        Keep("topic-1", sentThen);
        _dispatcher.Dispatch(new ConversationRestored("topic-1", [sentThen with { EntryId = "named-since" }]));
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "hello"));

        await _effect.HandleSelectTopicAsync("topic-1");

        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("hello");
    }

    // Deleted, or no longer this person's to see, since the device kept it: the hub says so, and what
    // the device kept of it is not left on screen as if it were still there.
    [Fact]
    public async Task HandleSelectTopicAsync_AKeptCopyOfAConversationTheHubRefuses_IsTakenOffThePage()
    {
        GivenTopic("topic-1");
        _dispatcher.Dispatch(new ConversationRestored("topic-1", [Message("m-0", "kept")]));
        _topicService.ThrowOnGetHistory = new HubException(TopicRefusals.NoSuchConversation);

        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        await Tests.Eventually.Until(() => _topicsStore.State.SelectedTopicId is null, "the conversation to be closed");
        _topicsStore.State.Find("topic-1").ShouldBeNull();
        _messagesStore.State.MessagesByTopic.ShouldNotContainKey("topic-1");
        _messagesStore.State.RestoredTopics.ShouldBeEmpty();
    }

    private void Keep(string topicId, params ChatMessageModel[] messages) =>
        _lastVisit.Kept[KeptConversation.KeyOf(topicId)] =
            LastVisitJson.Write(new KeptConversation(LastVisit.CurrentVersion, topicId, messages));

    [Fact]
    public void Dispatch_SelectTopicWithNoTopicId_DoesNothing()
    {
        GivenTopic("topic-1");

        _dispatcher.Dispatch(new SelectTopic(null));

        _calls.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Dispatch_SelectTopic_FaultIsLoggedRatherThanDiscarded()
    {
        GivenTopic("topic-1");
        _topicService.ThrowOnGetHistory = new InvalidOperationException("history unavailable");

        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        var entry = await _logger.WaitForEntryAsync();
        entry.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("history unavailable");
    }

    private void GivenTopic(string topicId, long held = 0, long read = 0)
    {
        var topic = new StoredTopic
        {
            TopicId = topicId,
            ChatId = 10,
            ThreadId = 20,
            AgentId = "agent-1",
            Name = "Topic",
            MessageCount = held,
            ReadPosition = read
        };

        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _calls.Reset();
    }

    private static ChatMessageModel Message(string messageId, string content) =>
        new() { Role = "assistant", Content = content, MessageId = messageId };

    [Fact]
    public async Task Disposed_StopsHandlingSelectTopic()
    {
        GivenTopic("topic-1");
        _effect.Dispose();

        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        await Task.Delay(50);
        _calls.Calls.ShouldBeEmpty();
    }

    public void Dispose()
    {
        _effect.Dispose();
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
        _toastStore.Dispose();
        _connectionStore.Dispose();
    }
}