using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Services;

//   StreamingServiceTests.cs               harness, and the send's entry point
//   StreamingServiceTests.History.cs       others' messages on the stream, and naming bubbles from the kept history
//   StreamingServiceTests.Accumulation.cs  what a send's stream builds, and its errors
//   StreamingServiceTests.Resume.cs        resuming a stream, and a resume racing a send
public sealed partial class StreamingServiceTests : IDisposable
{
    private readonly FakeChatMessagingService _messagingService = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly ToastStore _toastStore;
    private readonly ApprovalStore _approvalStore;
    private readonly UserIdentityStore _userIdentityStore;
    private readonly AgentSettingsStore _agentSettingsStore;
    private readonly FakeTopicService _topicService = new();
    private readonly TopicStreams _topicStreams;
    private readonly StreamingService _service;

    public StreamingServiceTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _approvalStore = new ApprovalStore(_dispatcher);
        _userIdentityStore = new UserIdentityStore(_dispatcher);
        _agentSettingsStore = new AgentSettingsStore(_dispatcher);
        _topicStreams = new TopicStreams(_dispatcher, _messagesStore);
        _service = new StreamingService(
            _messagingService,
            _dispatcher,
            _topicService,
            _topicsStore,
            _messagesStore,
            _agentSettingsStore,
            new ComposerStore(_dispatcher),
            _topicStreams,
            new MessagePipeline(_dispatcher, _messagesStore, _topicStreams, NullLogger<MessagePipeline>.Instance));
    }

    public void Dispose()
    {
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
        _toastStore.Dispose();
        _approvalStore.Dispose();
        _userIdentityStore.Dispose();
        _agentSettingsStore.Dispose();
    }

    private StoredTopic CreateTopic(string? topicId = null, string agentId = "test-agent")
    {
        var topic = new StoredTopic
        {
            TopicId = topicId ?? Guid.NewGuid().ToString(),
            ChatId = Random.Shared.NextInt64(1000, 9999),
            ThreadId = Random.Shared.NextInt64(1000, 9999),
            AgentId = agentId,
            Name = "Test Topic",
            CreatedAt = DateTime.UtcNow
        };
        _dispatcher.Dispatch(new AddTopic(topic));
        return topic;
    }

    private IReadOnlyList<ChatMessageModel> MessagesFor(string topicId)
        => _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId) ?? [];

    // The entry points return once the stream is open, not once it has finished.
    private async Task SendAndDrainAsync(StoredTopic topic, string message = "test")
    {
        await _service.SendMessageAsync(topic, message);
        await DrainAsync(topic);
    }

    private async Task<bool> ResumeAndDrainAsync(
        StoredTopic topic, ChatMessageModel streamingMessage, string startMessageId)
    {
        var lease = _topicStreams.TryBeginResume(topic.TopicId);
        if (lease is null)
        {
            return false;
        }

        _service.TryShowResumedStream(lease, streamingMessage, startMessageId);
        var started = await _service.TryReadResumedStreamAsync(lease, topic);
        if (!started)
        {
            lease.Complete();
        }

        await DrainAsync(topic);
        return started;
    }

    // The stream's own ending, not a timed look for its after-effects.
    private Task DrainAsync(StoredTopic topic) =>
        _topicStreams.Snapshot(topic.TopicId).Completion ?? Task.CompletedTask;

    public enum ExceptionKind
    {
        OperationCanceled,
        TaskCanceled,
        EmptyMessage,
        InvalidOperation,
        ContainsOperationCanceledText
    }

    public enum ErrorChunkKind
    {
        OperationCanceledText,
        NonTransient
    }

    // Announce marks the topic streaming before the body runs; a fault in the body must not strand it busy.
    [Fact]
    public async Task SendMessageAsync_ExceptionMidStream_LeavesNoActiveStream()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.SetExceptionToThrow(new InvalidOperationException("mid-stream fault"));

        await _service.SendMessageAsync(topic, "test");

        _topicStreams.Snapshot(topic.TopicId).HasStream.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.Contains(topic.TopicId).ShouldBeFalse();
    }

    // The store buffers only a topic it knows is streaming, so the send announces before the first chunk.
    [Fact]
    public async Task SendMessageAsync_WhileTheReplyArrives_TheChunksReachTheStreamingBuffer()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var buffered = new List<string?>();
        using var subscription = _streamingStore.StateObservable.Subscribe(state =>
            buffered.Add(state.StreamingByTopic.GetValueOrDefault(topic.TopicId)?.Content));

        _messagingService.EnqueueContent("Hello");

        await _service.SendMessageAsync(topic, "test");
        await DrainAsync(topic);

        buffered.ShouldContain("Hello");
    }

    [Fact]
    public async Task SendMessageAsync_SettingsDifferFromDefaults_PassesConfigPatch()
    {
        var agent = new AgentCatalogEntry("jack", "Jack", null, DefaultModel: "luna", DefaultReasoningEffort: "low");
        _dispatcher.Dispatch(new SetAgents([agent]));
        var topic = CreateTopic(agentId: "jack");
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _dispatcher.Dispatch(new SetAgentModel("jack", "z-ai/glm-5.2"));

        _messagingService.EnqueueContent("Response");

        await _service.SendMessageAsync(topic, "hello");

        _messagingService.LastConfigPatch.ShouldBe(new AgentConfigPatch { Model = "z-ai/glm-5.2" });
    }

    [Fact]
    public async Task SendMessageAsync_SettingsMatchDefaults_PassesNullPatch()
    {
        var agent = new AgentCatalogEntry("jack", "Jack", null, DefaultModel: "luna", DefaultReasoningEffort: "low");
        _dispatcher.Dispatch(new SetAgents([agent]));
        var topic = CreateTopic(agentId: "jack");
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));

        _messagingService.EnqueueContent("Response");

        await _service.SendMessageAsync(topic, "hello");

        _messagingService.LastConfigPatch.ShouldBeNull();
    }

    private static Exception ExceptionFor(ExceptionKind kind) => kind switch
    {
        ExceptionKind.OperationCanceled => new OperationCanceledException(),
        ExceptionKind.TaskCanceled => new TaskCanceledException(),
        ExceptionKind.EmptyMessage => new Exception(""),
        ExceptionKind.InvalidOperation => new InvalidOperationException("Something went wrong"),
        ExceptionKind.ContainsOperationCanceledText => new Exception("OperationCanceled"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string ErrorTextFor(ErrorChunkKind kind) => kind switch
    {
        ErrorChunkKind.OperationCanceledText => "OperationCanceled",
        ErrorChunkKind.NonTransient => "Connection reset by peer",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}