using Domain.DTOs.WebChat;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

public sealed class SendMessageEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly MessagesStore _messagesStore;
    private readonly TopicsStore _topicsStore;
    private readonly StreamingStore _streamingStore;
    private readonly SpaceStore _spaceStore;
    private readonly UserIdentityStore _userIdentityStore;
    private readonly ToastStore _toastStore;
    private readonly FakeChatSessionService _sessionService = new();
    private readonly FakeChatMessagingService _messagingService = new();
    private readonly FakeStreamResumeService _replies = new();
    private readonly FakeTopicService _topicService = new();
    private readonly RecordingLogger<TurnSender> _logger = new();
    private readonly FakeChatLiveConnection _liveConnection = new();
    private readonly ArmedClock _time = new();
    private readonly ConnectionStore _connectionStore;
    private readonly ComposerStore _composerStore;
    private readonly SendMessageEffect _effect;
    private readonly ReturnedMessagesEffect _returned;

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

        var open = new OpenConversation(_dispatcher, _topicsStore, _spaceStore);
        var agentSettings = new AgentSettingsStore(_dispatcher);
        var streams = new TopicStreams(_dispatcher, _messagesStore);
        var newConversation = new NewConversation(
            _dispatcher, _topicsStore, open, agentSettings, new ApprovalWaiverStore(_dispatcher), _sessionService,
            _topicService, new FakeApprovalService(), _liveConnection, _time);
        _effect = new SendMessageEffect(
            _dispatcher,
            _topicsStore,
            _messagesStore,
            new TurnSender(
                _messagingService, _sessionService, _liveConnection, _replies, newConversation, open, _dispatcher, streams,
                _topicsStore, _messagesStore, _connectionStore, agentSettings, _composerStore, _userIdentityStore, _time, _logger),
            new ConversationReads(
                _dispatcher, _topicService, _topicsStore, _messagesStore, new FakePageVisibility(), NullLogger<ConversationReads>.Instance),
            streams,
            _messagingService,
            NullLogger<SendMessageEffect>.Instance);
        _returned = new ReturnedMessagesEffect(
            _dispatcher, _topicsStore, _connectionStore, _messagingService, NullLogger<ReturnedMessagesEffect>.Instance);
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
        _topicService.SetHistory(1, 1,
            new ChatHistoryMessage(null, "user", "a story", null, null, EntryId: "u1"),
            new ChatHistoryMessage("m1", "assistant", "Once upon ", null, null, EntryId: "a1", IsInterrupted: true),
            new ChatHistoryMessage(null, "assistant", "failed", null, null, IsError: true, EntryId: "e1"));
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
        var sent = new TaskCompletionSource<SendMessage>();
        var continued = 0;
        using var a = _dispatcher.RegisterHandler<ContinueReply>(_ => continued++);
        using var b = _dispatcher.RegisterHandler<SendMessage>(x => sent.TrySetResult(x));

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        (await sent.Task.WaitAsync(TimeSpan.FromSeconds(5))).Message.ShouldBe("a story");
        continued.ShouldBe(0);
    }

    // Whatever the history would have said, the person pressed Retry, and nothing at all came of it.
    [Fact]
    public async Task RetryLastMessage_WhereTheHistoryCannotBeRead_AsksAgain()
    {
        LoadAFailureAfterWords();
        _topicService.ThrowOnGetHistory = new InvalidOperationException("the store is away");
        var sent = new TaskCompletionSource<SendMessage>();
        using var a = _dispatcher.RegisterHandler<SendMessage>(x => sent.TrySetResult(x));

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        (await sent.Task.WaitAsync(TimeSpan.FromSeconds(5))).Message.ShouldBe("a story");
    }

    private void LoadAFailureAfterWords()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "a story", EntryId = "u1" },
            new ChatMessageModel { Role = "assistant", Content = "Once upon ", MessageId = "m1" },
            new ChatMessageModel { Role = "assistant", Content = "failed", IsError = true }
        ]));
    }

    // Two messages steered into one reply that failed: Retry sends the last of them again, in its place, and
    // leaves the first drawn above it, as the agent keeps the turn it retries, both messages then one answer.
    // It is named, so the agent takes nobody else's words for it: by its name in the conversation, or before the
    // page read that, by the id it went under.
    [Theory]
    [InlineData("u2", "u2")]
    [InlineData(null, "c-1")]
    public void RetryLastMessage_AfterAFailedTurnOfTwoMessages_SendsTheLastByName_AndKeepsTheFirstAboveIt(
        string? entryId, string named)
    {
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "no, the other one" },
            new ChatMessageModel { Role = "user", Content = "and in red", EntryId = entryId, CorrelationId = "c-1" },
            new ChatMessageModel { Role = "assistant", Content = "failed", IsError = true }
        ]));
        SendMessage? sent = null;
        using var watch = _dispatcher.RegisterHandler<SendMessage>(x => sent ??= x);

        _dispatcher.Dispatch(new RetryLastMessage("topic-1"));

        sent.ShouldNotBeNull().Message.ShouldBe("and in red");
        sent.RetryOf.ShouldBe(named);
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
    public async Task SendMessage_WhoseSendFaults_LogsTheFault_RaisesTheToast_AndGivesTheWordsBack()
    {
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        _messagingService.Answer = _ => throw new InvalidOperationException("send faulted");

        _dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        var entry = await _logger.WaitForEntryAsync();
        entry.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("send faulted");
        _toastStore.State.Toasts.Count.ShouldBe(1);
        _composerStore.State.Handed!.Text.ShouldBe("hello");
        _messagesStore.State.MessagesByTopic["topic-1"].ShouldBeEmpty();
    }

    [Fact]
    public async Task Disposed_StopsHandlingSendMessage()
    {
        var topic = new StoredTopic
        { TopicId = "topic-1", AgentId = "agent-1", ChatId = 1, ThreadId = 1, Name = "Test" };
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _effect.Dispose();

        _dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await Task.Delay(50);
        _messagingService.Sent.ShouldBeEmpty();
    }

    public void Dispose()
    {
        _effect.Dispose();
        _returned.Dispose();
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