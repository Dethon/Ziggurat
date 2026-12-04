using System.Collections.Concurrent;
using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

// Each topic's live reply stream and the queue behind it, in hub memory (chat-queue.md).
//   StreamService.cs            state, locks, the agent-order gate, lookups
//   StreamService.Streams.cs    opening, joining, writing and cancelling a topic's broadcast stream
//   StreamService.Replies.cs    the agent's replies: written, held for a steer, or ending a turn
//   StreamService.Queue.cs      places held on a running stream, enqueue, withdraw, dispatched starts
//   StreamService.Steering.cs   steers sent into the running turn, and drawn at its end
//   StreamService.TurnEnd.cs    what follows a turn's end: steers, the queue's head, or the stream's end
//   StreamService.Stop.cs       stop, unshare and delete: queued words handed back or forgotten
//   ReplyPush.cs                the push an ended stream sends phones
public sealed partial class StreamService(
    SessionService sessionService,
    IThreadStateStore threadStore,
    IPushNotificationService pushNotificationService,
    TimeProvider time,
    ILogger<StreamService> logger) : IStreamService, IDisposable
{
    private readonly ConcurrentDictionary<string, BroadcastChannel<ChatStreamMessage>> _responseChannels = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellationTokens = new();
    private readonly ConcurrentDictionary<string, StreamBuffer> _streamBuffers = new();
    private readonly ConcurrentDictionary<string, string> _currentPrompts = new();
    private readonly ConcurrentDictionary<string, string> _currentSenderIds = new();
    private readonly ReplyPush _push = new(threadStore, pushNotificationService, logger);

    // How much of a finished reply its push shows (ReplyPush): a phone draws a line or two.
    public const int PushExcerptLength = 140;

    // Each topic's queue and what hangs off it, kept under _streamLock with the stream itself: a message
    // is queued only while the topic streams, and the stream ends only once nothing is pending or queued.
    private readonly Dictionary<string, TopicQueue> _topics = new();
    private long _lastStreamId;

    // What unsharing took out of a topic, by sender: the topic is no longer theirs to take it from.
    // Under _streamLock.
    private readonly Dictionary<Account, List<QueuedMessage>> _unshared = new();

    // Steers sent and not drawn yet, every topic's: written under _streamLock, read without it, so a
    // reply chunk takes the lock only when its key is here. Safe: Steer adds the key before the agent is sent it.
    private readonly ConcurrentDictionary<string, byte> _waitingSteerKeys = new();

    // What an ended stream tells phones (ReplyPush), sent once _streamLock is let go.
    private sealed record EndedStream(
        ChannelSession Session, string TopicId, string SpaceSlug, string? TopicName, IReadOnlyList<ChatStreamMessage> Carried);

    // From the clock, so a page that heard the previous process never takes a restarted hub's changes for older.
    private long _queueRevision = time.GetUtcNow().UtcTicks;

    // Heads for QueueDispatcher to send. A channel, not a call, so send_reply's completion waits on
    // nothing the head's sending does, and the dispatcher (which writes on these streams) is no dependency.
    private readonly Channel<QueuedTurn> _dispatches = Channel.CreateUnbounded<QueuedTurn>(
        new UnboundedChannelOptions { SingleReader = true });

    // Queue changes with no hub call in hand (a fire attaching mid-turn), for the dispatcher to tell: this
    // service writes, it never tells.
    private readonly Channel<QueueChange> _queueChanges = Channel.CreateUnbounded<QueueChange>(
        new UnboundedChannelOptions { SingleReader = true });

    // Bumped when who may see a topic changes, so a streaming reply re-asks only then (ChatHub.WhileTheyMaySee).
    private readonly ConcurrentDictionary<string, int> _audiences = new();
    private readonly Lock _streamLock = new();

    // A queued turn starts wholly before a stop's cancel (it is the turn cancelled) or not at all: just
    // behind it the agent would take it for a turn of its own. One for every topic; each step is in memory.
    private readonly SemaphoreSlim _agentOrder = new(1, 1);

    // Buffer-and-write is one step and a join's take-buffer-and-subscribe is one, so a joiner misses
    // nothing and sees nothing twice.
    private readonly Lock _writeLock = new();
    private bool _disposed;

    // Every step that tells the agent of a turn's start or stop goes through here (_agentOrder).
    public async Task<T> InAgentOrderAsync<T>(Func<Task<T>> step)
    {
        await _agentOrder.WaitAsync();
        try
        {
            return await step();
        }
        finally
        {
            _agentOrder.Release();
        }
    }

    // Never create, so asking about a topic with nothing queued leaves nothing behind.
    private RunningQueue? RunningOf(string topicId) => _topics.GetValueOrDefault(topicId)?.Running;

    private RunningQueue? RunningOn(StreamKey stream) => RunningOf(stream.TopicId) is { } running && running.Stream == stream ? running : null;

    private TopicQueue TopicOf(string topicId)
    {
        if (!_topics.TryGetValue(topicId, out var topic))
        {
            _topics[topicId] = topic = new TopicQueue();
        }

        return topic;
    }

    private void DropIfEmpty(string topicId, TopicQueue topic)
    {
        if (topic.IsEmpty)
        {
            _topics.Remove(topicId);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dispatches.Writer.TryComplete();
        _queueChanges.Writer.TryComplete();

        foreach (var channel in _responseChannels.Values)
        {
            channel.Complete();
        }

        foreach (var cts in _cancellationTokens.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }
}