using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakeChatMessagingService : IChatMessagingService
{
    private readonly Queue<ChatStreamMessage> _enqueuedMessages = new();
    private readonly Dictionary<string, StreamState> _streamStates = new();
    private readonly HashSet<string> _cancelledTopics = new();
    private readonly List<TurnRequest> _sent = [];
    private bool _blockUntilComplete;
    private readonly TaskCompletionSource _completionSource = new();
    private Exception? _exceptionToThrow;

    public IReadOnlyList<TurnRequest> Sent
    {
        get
        {
            lock (_sent)
            {
                return [.. _sent];
            }
        }
    }

    // What the hub answers each send, or throws.
    public Func<TurnRequest, SendReceipt> Answer { get; set; } = _ => new SendReceipt(SendOutcome.Started, Stream: 1);

    public void SetExceptionToThrow(Exception? exception)
    {
        _exceptionToThrow = exception;
    }

    public void SetBlockUntilComplete(bool block)
    {
        _blockUntilComplete = block;
    }

    public void UnblockCompletion()
    {
        _completionSource.TrySetResult();
    }

    public int StreamDelayMs { get; set; } = 0;

    public void EnqueueMessages(params ChatStreamMessage[] messages)
    {
        foreach (var msg in messages)
        {
            _enqueuedMessages.Enqueue(msg);
        }
    }

    public void EnqueueContent(params string[] contents)
    {
        var messageId = Guid.NewGuid().ToString();
        foreach (var content in contents)
        {
            _enqueuedMessages.Enqueue(new ChatStreamMessage { Content = content, MessageId = messageId });
        }

        _enqueuedMessages.Enqueue(new ChatStreamMessage { IsComplete = true, MessageId = messageId });
    }

    public void EnqueueReasoning(params string[] reasonings)
    {
        var messageId = Guid.NewGuid().ToString();
        foreach (var reasoning in reasonings)
        {
            _enqueuedMessages.Enqueue(new ChatStreamMessage { Reasoning = reasoning, MessageId = messageId });
        }
    }

    public void EnqueueError(string error)
    {
        _enqueuedMessages.Enqueue(new ChatStreamMessage { Error = error, IsComplete = true });
    }

    public void SetStreamState(string topicId, StreamState state)
    {
        _streamStates[topicId] = state;
    }

    public void ClearStreamState(string topicId)
    {
        _streamStates.Remove(topicId);
    }

    public IReadOnlySet<string> CancelledTopics => _cancelledTopics;

    // Set to answer not live for every call, the way a transport between connections does.
    public bool NotLive { get; set; }

    public Task<HubResult<SendReceipt>> SendTurnAsync(TurnRequest turn)
    {
        lock (_sent)
        {
            _sent.Add(turn);
        }

        return Task.FromResult(NotLive ? HubResult<SendReceipt>.NotLive : HubResult<SendReceipt>.Answered(Answer(turn)));
    }

    // Answers before the wire would: the real connection opens a hub stream by pulling its
    // first chunk, so a real resume does not come back until the reply next speaks. That
    // timing is modelled one seam down, in FakeHubConnection, and pinned by
    // TopicStreamFlowTests.AResume_WhileTheReplyIsBetweenChunks_ShowsWhatItHasWrittenWithoutWaiting.
    public StreamSeen? LastResumeSeen { get; private set; }

    public Task<HubResult<IAsyncEnumerable<ChatStreamMessage>>> ResumeStreamAsync(string topicId, StreamSeen? seen = null) =>
        Task.FromResult((LastResumeSeen = seen) is var _ && NotLive
            ? HubResult<IAsyncEnumerable<ChatStreamMessage>>.NotLive
            : HubResult<IAsyncEnumerable<ChatStreamMessage>>.Answered(ResumeChunks()));

    // The failure stays inside the iteration: a stream that opens and then breaks is a
    // different thing from one that could never open, and both have tests.
    private async IAsyncEnumerable<ChatStreamMessage> ResumeChunks()
    {
        if (_exceptionToThrow is not null)
        {
            throw _exceptionToThrow;
        }

        if (_blockUntilComplete)
        {
            await _completionSource.Task;
        }

        while (_enqueuedMessages.TryDequeue(out var msg))
        {
            if (StreamDelayMs > 0)
            {
                await Task.Delay(StreamDelayMs);
            }

            yield return msg;
        }
    }

    // Holds the answer about where a reply is open, so a test can see what is asked without waiting for it.
    public TaskCompletionSource? StreamStateGate { get; set; }

    public async Task<HubResult<StreamState>> GetStreamStateAsync(string topicId)
    {
        if (StreamStateGate is not null)
        {
            await StreamStateGate.Task;
        }

        return NotLive
            ? HubResult<StreamState>.NotLive
            : HubResult<StreamState>.Answered(_streamStates.GetValueOrDefault(topicId));
    }

    public Task<HubResult<Nothing>> CancelTopicAsync(string topicId)
    {
        if (NotLive)
        {
            return Task.FromResult(HubResult<Nothing>.NotLive);
        }

        _cancelledTopics.Add(topicId);
        return Task.FromResult(HubResult<Nothing>.Answered(default));
    }

    public Task<HubResult<QueueChangedNotification>> GetQueueAsync(string topicId) =>
        Task.FromResult(HubResult<QueueChangedNotification>.NotLive);

    public Task<HubResult<Nothing>> RemoveQueuedAsync(string topicId, string queuedId) =>
        Task.FromResult(HubResult<Nothing>.NotLive);

    public Task<HubResult<ReturnedMessage>> TakeBackQueuedAsync(string topicId, string queuedId) =>
        Task.FromResult(HubResult<ReturnedMessage>.NotLive);

    public Task<HubResult<Nothing>> SteerQueuedAsync(string topicId, string queuedId) =>
        Task.FromResult(HubResult<Nothing>.NotLive);

    public Task<HubResult<IReadOnlyList<ReturnedMessage>>> TakeReturnedAsync(string topicId) =>
        Task.FromResult(new HubResult<IReadOnlyList<ReturnedMessage>>(true, []));

    public Task<HubResult<IReadOnlyList<ReturnedMessage>>> TakeUnsharedAsync() =>
        Task.FromResult(new HubResult<IReadOnlyList<ReturnedMessage>>(true, []));
}