using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

public sealed class SendMessageEffectTests : IDisposable
{
    private readonly FakeTopicService _topicService = new();
    private readonly Dispatcher _dispatcher;
    private readonly MessagesStore _messagesStore;
    private readonly TopicsStore _topicsStore;
    private readonly StreamingStore _streamingStore;
    private readonly SpaceStore _spaceStore;
    private readonly UserIdentityStore _userIdentityStore;
    private readonly ToastStore _toastStore;
    private readonly Mock<IChatSessionService> _mockSessionService;
    private readonly Mock<IStreamingService> _mockStreamingService;
    private readonly RecordingLogger<SendMessageEffect> _logger = new();
    private readonly FakeChatLiveConnection _liveConnection = new();
    private readonly ArmedClock _time = new();
    private readonly ConnectionStore _connectionStore;
    private readonly ComposerStore _composerStore;
    private readonly SendMessageEffect _effect;

    public SendMessageEffectTests()
    {
        _dispatcher = new Dispatcher();
        _topicsStore = new TopicsStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);
        _userIdentityStore = new UserIdentityStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _connectionStore = new ConnectionStore(_dispatcher);
        _composerStore = new ComposerStore(_dispatcher);
        _dispatcher.Dispatch(new ConnectionConnected());
        _mockSessionService = new Mock<IChatSessionService>();
        _mockStreamingService = new Mock<IStreamingService>();

        var pipeline = new MessagePipeline(
            _dispatcher, _messagesStore, new TopicStreams(_dispatcher, _messagesStore),
            NullLogger<MessagePipeline>.Instance);

        _effect = new SendMessageEffect(
            _dispatcher,
            _topicsStore,
            _messagesStore,
            _mockSessionService.Object,
            _mockStreamingService.Object,
            new TopicStreams(_dispatcher, _messagesStore),
            _topicService,
            new FakeChatMessagingService(),
            _liveConnection,
            _connectionStore,
            _userIdentityStore,
            pipeline,
            _composerStore,
            _spaceStore,
            new AgentSettingsStore(_dispatcher),
            _time,
            _logger);
    }

    // A reroll answers the message already shown again: it opens the stream asking for that, on the
    // model it was asked on, and draws no second copy of the message.
    [Fact]
    public async Task SendRerun_OpensARerunStream_AndDrawsNoNewMessage()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "hola", EntryId = "u1" }]));
        var patch = new AgentConfigPatch { Model = "other/model" };
        var rerun = new TaskCompletionSource();
        _mockStreamingService
            .Setup(s => s.RerunAsync(It.IsAny<StoredTopic>(), "hola", "u1", patch, It.IsAny<IReadOnlyList<AttachmentReference>>()))
            .Callback(() => rerun.TrySetResult())
            .Returns(Task.CompletedTask);

        _dispatcher.Dispatch(new SendRerun("topic-1", "hola", [], "u1", patch));
        await rerun.Task.WaitAsync(TimeSpan.FromSeconds(5));

        _messagesStore.State.MessagesByTopic["topic-1"].ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ContinueReply_AsksForTheCutOffReplyToGoOn()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        var asked = new TaskCompletionSource();
        _mockStreamingService.Setup(s => s.ContinueAsync(It.IsAny<StoredTopic>()))
            .Callback(() => asked.TrySetResult()).Returns(Task.CompletedTask);

        _dispatcher.Dispatch(new ContinueReply("topic-1"));

        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The app opens on the device's copy of the last conversation, and the person may type at once. What
    // they send goes onto the conversation as the hub has it: sent onto the copy, the copy was never
    // replaced, since replacing it then would have taken the message off the page.
    [Fact]
    public async Task SendMessage_OntoTheDevicesCopy_ReadsTheConversationFromTheHubFirst()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _dispatcher.Dispatch(new ConversationRestored("topic-1", [new ChatMessageModel { Role = "assistant", Content = "as kept" }]));
        _topicService.SetHistory(1, 1, TestChat.HistoryMessage("m-1", "as the hub has it"));

        _dispatcher.Dispatch(new SendMessage("topic-1", "one more thing"));

        await TestChat.Eventually(() =>
            _messagesStore.State.MessagesByTopic.GetValueOrDefault("topic-1", []).Any(m => m.Content == "one more thing"));
        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content).ShouldBe(["as the hub has it", "one more thing"]);
        _messagesStore.State.RestoredTopics.ShouldBeEmpty();
    }

    // An open conversation whose row left the list — archived, filtered out, or another list is shown —
    // is still the one on screen. The send threw for want of the row and told the person they were offline.
    [Fact]
    public async Task SendMessage_InAnOpenTopicWithNoRow_IsSent()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        _dispatcher.Dispatch(new TopicsLoaded([]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);

        _dispatcher.Dispatch(new SendMessage("topic-1", "one more thing"));

        await TestChat.Eventually(() =>
            _messagesStore.State.MessagesByTopic.GetValueOrDefault("topic-1", []).Any(m => m.Content == "one more thing"));
        _toastStore.State.Toasts.ShouldBeEmpty();
    }

    // A Continue that failed is retried as Continue: sending the question again would answer it twice. The
    // same rows are a turn that failed after its first words (FailedTurnHistoryTests), retried the same way.
    [Fact]
    public void RetryLastMessage_AfterAFailedContinue_ContinuesAgain()
    {
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "a story" },
            new ChatMessageModel { Role = "assistant", Content = "Once upon ", IsInterrupted = true },
            new ChatMessageModel { Role = "assistant", Content = "refused", IsError = true }
        ]));
        ContinueReply? continued = null;
        var sent = 0;
        using var a = _dispatcher.RegisterHandler<ContinueReply>(x => continued = x);
        using var b = _dispatcher.RegisterHandler<SendMessage>(_ => sent++);

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        continued.ShouldBe(new ContinueReply("topic-1"));
        sent.ShouldBe(0);
    }

    // The same for a turn cut off while it worked: what it ends on is a call's message, not the words.
    [Fact]
    public void RetryLastMessage_AfterAFailedContinueOfATurnCutOffAtItsCalls_ContinuesAgain()
    {
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "look it up" },
            new ChatMessageModel { Role = "assistant", Content = "Let me look.", EntryId = "a1", IsInterrupted = true },
            new ChatMessageModel { Role = "assistant", Tools = [new ToolCallStep { CallId = "c1", Name = "lookup" }] },
            new ChatMessageModel { Role = "assistant", Content = "refused", IsError = true }
        ]));
        ContinueReply? continued = null;
        var sent = 0;
        using var a = _dispatcher.RegisterHandler<ContinueReply>(x => continued = x);
        using var b = _dispatcher.RegisterHandler<SendMessage>(_ => sent++);

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        continued.ShouldBe(new ContinueReply("topic-1"));
        sent.ShouldBe(0);
    }

    // Retried before the page read the history again after a turn that failed while it spoke: whether the
    // words it drew were kept, cut off, decides between carrying the turn on and asking again, so the
    // history is read first. Kept, the turn is carried on, and its tools do not run again.
    [Fact]
    public async Task RetryLastMessage_BeforeTheFailedTurnIsNamed_ContinuesWhatItKept()
    {
        LoadAFailureAfterWords();
        _mockStreamingService.Setup(s => s.CatchUpWithHistoryAsync(It.IsAny<StoredTopic>()))
            .Callback(() => _dispatcher.Dispatch(new EntryIdsLearned("topic-1",
            [
                new ChatHistoryMessage(null, "user", "a story", null, null, EntryId: "u1"),
                new ChatHistoryMessage("m1", "assistant", "Once upon ", null, null, EntryId: "a1", IsInterrupted: true),
                new ChatHistoryMessage(null, "assistant", "failed", null, null, IsError: true, EntryId: "e1")
            ])))
            .Returns(Task.CompletedTask);
        var continued = new TaskCompletionSource<ContinueReply>();
        var sent = 0;
        using var a = _dispatcher.RegisterHandler<ContinueReply>(x => continued.TrySetResult(x));
        using var b = _dispatcher.RegisterHandler<SendMessage>(_ => sent++);

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        (await continued.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(new ContinueReply("topic-1"));
        sent.ShouldBe(0);
    }

    // Not kept (the history holds no such words), the turn failed whole, and its message is sent again.
    [Fact]
    public async Task RetryLastMessage_BeforeTheFailedTurnIsNamed_AsksAgainWhenNothingWasKept()
    {
        LoadAFailureAfterWords();
        _mockStreamingService.Setup(s => s.CatchUpWithHistoryAsync(It.IsAny<StoredTopic>())).Returns(Task.CompletedTask);
        var sent = new TaskCompletionSource<SendMessage>();
        var continued = 0;
        using var a = _dispatcher.RegisterHandler<ContinueReply>(_ => continued++);
        using var b = _dispatcher.RegisterHandler<SendMessage>(x => sent.TrySetResult(x));

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        (await sent.Task.WaitAsync(TimeSpan.FromSeconds(5))).Message.ShouldBe("a story");
        continued.ShouldBe(0);
    }

    private void LoadAFailureAfterWords()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "a story", EntryId = "u1" },
            new ChatMessageModel { Role = "assistant", Content = "Once upon ", MessageId = "m1" },
            new ChatMessageModel { Role = "assistant", Content = "failed", IsError = true }
        ]));
    }

    // Two messages steered into one reply that failed: Retry sends the last of them again, in its place, and
    // leaves the first drawn above it, as the agent keeps the turn it retries, both messages then one answer.
    [Fact]
    public void RetryLastMessage_AfterAFailedTurnOfTwoMessages_SendsTheLast_AndKeepsTheFirstAboveIt()
    {
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "no, the other one" },
            new ChatMessageModel { Role = "user", Content = "and in red" },
            new ChatMessageModel { Role = "assistant", Content = "failed", IsError = true }
        ]));
        SendMessage? sent = null;
        using var watch = _dispatcher.RegisterHandler<SendMessage>(x => sent ??= x);

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        sent.ShouldNotBeNull().Message.ShouldBe("and in red");
        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content)
            .ShouldBe(["no, the other one", "and in red"]);
    }

    [Fact]
    public void RetryLastMessage_InterleavedErrors_PicksLastUserMessage()
    {
        // Arrange
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _mockSessionService
            .Setup(s => s.CurrentTopic)
            .Returns(topic);

        var messages = new List<ChatMessageModel>
        {
            new() { Role = "user", Content = "First message" },
            new() { Role = "assistant", Content = "Old error", IsError = true },
            new() { Role = "user", Content = "Second message" },
            new() { Role = "assistant", Content = "New error", IsError = true }
        };
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", messages));

        // Act
        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        // Assert - only trailing error removed, non-trailing error preserved
        var remaining = _messagesStore.State.MessagesByTopic["topic-1"];
        remaining.ShouldContain(m => m.Content == "Old error");
        remaining.ShouldNotContain(m => m.Content == "New error");

        // Assert - "Second message" was resent in its own place: the retry takes the failed turn's,
        // as the conversation the agent keeps does, so it reads once rather than twice.
        remaining.Count(m => m.Role == "user" && m.Content == "Second message").ShouldBe(1);
        remaining.Select(m => m.Content).Take(3).ShouldBe(["First message", "Old error", "Second message"]);
    }

    [Fact]
    public async Task Dispatch_SendMessageWhoseSendTaskFaults_LogsTheFaultAndRaisesTheToast()
    {
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _mockStreamingService
            .Setup(s => s.SendMessageAsync(It.IsAny<StoredTopic>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(Task.FromException(new InvalidOperationException("send faulted")));

        _dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        var entry = await _logger.WaitForEntryAsync();
        entry.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("send faulted");
        _toastStore.State.Toasts.Count.ShouldBe(1);
    }

    // A conversation started while the list shows another person's is the starter's own: it is theirs
    // from the start, and the list moves to theirs, once the server holds it, so it is listed there.
    [Fact]
    public async Task ANewConversation_StartedWhileListingAnotherPersons_IsOwnAndMovesTheListToMine()
    {
        _dispatcher.Dispatch(new SignedIn(new SignedInPerson("olga", "Olga", null, "home", ["member", "sees-all"])));
        _dispatcher.Dispatch(new SelectAgent("jonas"));
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Of("fran")));
        StoredTopic? started = null;
        _mockSessionService.Setup(s => s.StartSessionAsync(It.IsAny<StoredTopic>()))
            .Callback<StoredTopic>(topic => started = topic)
            .ReturnsAsync(HubResult<bool>.Answered(true));
        var chosen = new List<TopicFilter>();
        using var _ = _dispatcher.RegisterHandler<ChooseTopicFilter>(action => chosen.Add(action.Filter));

        _dispatcher.Dispatch(new SendMessage(null, "hello"));

        await Tests.Eventually.Until(() => chosen.Count > 0, "the list to move to the starter's own");
        chosen.ShouldBe([TopicFilter.Mine]);
        (started!.OwnerId, started.TenantId).ShouldBe(("olga", "home"));
    }

    [Fact]
    public async Task ANewConversation_StartedWhileListingTheStartersOwn_LeavesTheListAsItIs()
    {
        _dispatcher.Dispatch(new SignedIn(new SignedInPerson("olga", "Olga", null, "home", ["member", "sees-all"])));
        _dispatcher.Dispatch(new SelectAgent("jonas"));
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Mine));
        _mockSessionService.Setup(s => s.StartSessionAsync(It.IsAny<StoredTopic>()))
            .ReturnsAsync(HubResult<bool>.Answered(true));
        var chosen = new List<TopicFilter>();
        using var _ = _dispatcher.RegisterHandler<ChooseTopicFilter>(action => chosen.Add(action.Filter));

        _dispatcher.Dispatch(new SendMessage(null, "hello"));

        await Tests.Eventually.Until(() => _topicsStore.State.Topics.Count == 1, "the new conversation's row");
        await Tests.Eventually.Settle();
        chosen.ShouldBeEmpty();
    }

    // A send made while the connection is being rebuilt is the person's, made once: it waits for the
    // connection, said to be waiting, instead of being refused for an interruption that is nearly over.
    [Fact]
    public async Task SendMessage_WhileNotLive_IsHeldAndSentOnceTheConnectionIsBack()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _dispatcher.Dispatch(new ConnectionClosed());
        var back = new TaskCompletionSource<bool>();
        _liveConnection.EnsureLive = () => back.Task;

        _dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        _composerStore.State.HeldSend.ShouldBe("hello");
        _messagesStore.State.MessagesByTopic.ContainsKey("topic-1").ShouldBeFalse();

        back.SetResult(true);

        await Tests.Eventually.Until(() => _composerStore.State.HeldSend is null, "the held send to go");
        await Tests.Eventually.Until(
            () => _mockStreamingService.Invocations.Any(i => i.Method.Name == nameof(IStreamingService.SendMessageAsync)),
            "the held message to be sent");
        _toastStore.State.Toasts.ShouldBeEmpty();
    }

    [Fact]
    public async Task SendMessage_WhenTheConnectionDoesNotComeBack_GoesBackToTheComposerWithOneToast()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _dispatcher.Dispatch(new ConnectionClosed());

        _dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        _composerStore.State.HeldSend.ShouldBe("hello");

        await _time.WaitForLiveAsync(SendMessageEffect.HoldRetryDelay);
        _time.Advance(SendMessageEffect.HoldFor);
        await Tests.Eventually.Until(() => _composerStore.State.HeldSend is null, "the hold to give up");

        _composerStore.State.Handed!.Text.ShouldBe("hello");
        _toastStore.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(NotLiveToast.Message);
        _mockStreamingService.Invocations.ShouldNotContain(i => i.Method.Name == nameof(IStreamingService.SendMessageAsync));
    }

    [Fact]
    public async Task Disposed_StopsHandlingSendMessage()
    {
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _mockSessionService.Setup(s => s.CurrentTopic).Returns(topic);
        _effect.Dispose();

        _dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await Task.Delay(50);
        _mockStreamingService.Verify(
            s => s.SendMessageAsync(It.IsAny<StoredTopic>(), It.IsAny<string>(), It.IsAny<string?>()),
            Times.Never);
    }

    public void Dispose()
    {
        _effect.Dispose();
        _messagesStore.Dispose();
        _topicsStore.Dispose();
        _streamingStore.Dispose();
        _spaceStore.Dispose();
        _userIdentityStore.Dispose();
        _toastStore.Dispose();
        _connectionStore.Dispose();
        _composerStore.Dispose();
    }
}