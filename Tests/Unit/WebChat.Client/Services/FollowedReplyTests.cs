using Domain.DTOs.Channel;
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
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Services;

// What a page draws of a reply it follows (StreamResumeService), from the hub's state of its stream and its wire.
//   FollowedReplyTests.cs                harness, and what a reply's wire does to the page as it opens and breaks
//   FollowedReplyTests.History.cs        others' messages on the stream, and naming bubbles from the kept history
//   FollowedReplyTests.Accumulation.cs   what the stream builds, and its errors
//   FollowedReplyTests.Resume.cs         a stream taken up mid-reply, over what the page shows of it
//   FollowedReplyTests.SteeredResume.cs  the same anywhere in a long steered reply
public sealed partial class FollowedReplyTests : IDisposable
{
    private readonly FakeChatMessagingService _messagingService = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly ToastStore _toastStore;
    private readonly ApprovalStore _approvalStore;
    private readonly FakeTopicService _topicService = new();
    private readonly TopicStreams _topicStreams;
    private readonly FakePageVisibility _pageVisibility = new();
    private readonly ConversationReads _reads;
    private readonly StreamResumeService _service;

    public FollowedReplyTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _approvalStore = new ApprovalStore(_dispatcher);
        _topicStreams = new TopicStreams(_dispatcher, _messagesStore);
        _reads = new ConversationReads(
            _dispatcher, _topicService, _topicsStore, _messagesStore, _pageVisibility, NullLogger<ConversationReads>.Instance);
        _service = new StreamResumeService(
            _messagingService,
            new FakeApprovalService(),
            _dispatcher,
            _topicStreams,
            _topicsStore,
            _messagesStore,
            _reads,
            NullLogger<StreamResumeService>.Instance);
    }

    public void Dispose()
    {
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
        _toastStore.Dispose();
        _approvalStore.Dispose();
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

    // A reply that has just started, from its first chunk to its end.
    private async Task FollowAndDrainAsync(StoredTopic topic)
    {
        _messagingService.SetStreamState(topic.TopicId, Resumed(topic).State);
        await _service.FollowAsync(topic, started: null);
        await DrainAsync(topic);
    }

    // The reply as the hub's state has it: what its stream carried so far.
    private static ReplyResumed Resumed(StoredTopic topic, params ChatStreamMessage[] buffer) =>
        new(topic.TopicId, new StreamState(true, buffer, buffer.LastOrDefault()?.MessageId ?? "", null, null));

    private async Task ResumeAndDrainAsync(StoredTopic topic, ReplyResumed resumed)
    {
        _messagingService.SetStreamState(topic.TopicId, resumed.State);
        await _service.TryResumeStreamAsync(topic);
        await DrainAsync(topic);
    }

    // The stream's own ending, not a timed look for its after-effects.
    private Task DrainAsync(StoredTopic topic) =>
        _topicStreams.Snapshot(topic.TopicId).Completion ?? Task.CompletedTask;

    public enum ExceptionKind
    {
        OperationCanceled,
        InvalidOperation,
        ContainsOperationCanceledText
    }

    public enum ErrorChunkKind
    {
        OperationCanceledText,
        NonTransient
    }

    [Fact]
    public async Task AReplyWhoseReadingFaults_LeavesNoActiveStream()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.SetExceptionToThrow(new InvalidOperationException("mid-stream fault"));

        await FollowAndDrainAsync(topic);

        _topicStreams.Snapshot(topic.TopicId).HasStream.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.Contains(topic.TopicId).ShouldBeFalse();
    }

    // The store buffers only a topic it knows is streaming, so the reply is shown before its first chunk.
    [Fact]
    public async Task AReplyArriving_ReachesTheStreamingBufferChunkByChunk()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var buffered = new List<string?>();
        using var subscription = _streamingStore.StateObservable.Subscribe(state =>
            buffered.Add(state.StreamingByTopic.GetValueOrDefault(topic.TopicId)?.Content));
        _messagingService.EnqueueContent("Hello");

        await FollowAndDrainAsync(topic);

        buffered.ShouldContain("Hello");
    }

    private static Exception ExceptionFor(ExceptionKind kind) => kind switch
    {
        ExceptionKind.OperationCanceled => new OperationCanceledException(),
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