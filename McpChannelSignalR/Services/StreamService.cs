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
    // A topic's stream and what it has written so far, opened and ended as one: a writer holding a stream that
    // has since ended adds to what nobody reads any more, never to the topic.
    private sealed record LiveStream(long Number, BroadcastChannel<ChatStreamMessage> Channel, StreamBuffer Written)
    {
        // The keys of the turns it has carried, and how many the agent announced that have said nothing yet, whose keys
        // nobody has told the hub. Under _writeLock.
        public HashSet<string> Turns { get; } = [];

        public int Announced { get; set; }

        public static LiveStream Open(long number) => new(number, new BroadcastChannel<ChatStreamMessage>(), new StreamBuffer());
    }

    private readonly ConcurrentDictionary<string, LiveStream> _streams = new();

    // What the running turn answers, for a page that joins before the stream carries it.
    private sealed record Prompt(string Words, string? SenderId, string? SentAs);

    private readonly ConcurrentDictionary<string, Prompt> _prompts = new();

    // Streams just over, for a page that has read one's state and is still opening its wire (RestOf).
    private sealed record OverStream(LiveStream Stream, DateTimeOffset At);

    private readonly ConcurrentDictionary<string, OverStream> _justOver = new();
    private readonly ReplyPush _push = new(threadStore, pushNotificationService, logger);

    // A phone draws a line or two of the finished reply.
    public const int PushExcerptLength = 140;

    // Each topic's queue and what hangs off it, kept under _streamLock with the stream itself: a message
    // is queued only while the topic streams, and the stream ends only once nothing is pending or queued.
    private readonly Dictionary<string, TopicQueue> _topics = new();

    // What unsharing took out, by sender (no longer theirs to take from the topic). Under _streamLock.
    private readonly Dictionary<Account, List<QueuedMessage>> _unshared = new();

    // Steers sent and not drawn yet: written under _streamLock, read without it, so a reply chunk takes the
    // lock only when its key is here. Safe because Steer adds the key before the agent is sent it.
    private readonly ConcurrentDictionary<string, byte> _waitingSteerKeys = new();

    // What an ended stream tells phones (ReplyPush), sent once _streamLock is let go.
    private sealed record EndedStream(
        ChannelSession Session, string TopicId, string SpaceSlug, string? TopicName, IReadOnlyList<ChatStreamMessage> Carried);

    // From the clock, so a page that heard the previous process never takes a restarted hub's changes for older.
    private long _queueRevision = time.GetUtcNow().UtcTicks;

    // From the clock for the same reason (SendReceipt.Stream).
    private long _lastStreamId = time.GetUtcNow().UtcTicks;

    // Heads for QueueDispatcher to send. A channel, not a call, so send_reply's completion waits on
    // nothing the head's sending does, and the dispatcher (which writes on these streams) is no dependency.
    private readonly Channel<QueuedTurn> _dispatches = Channel.CreateUnbounded<QueuedTurn>(
        new UnboundedChannelOptions { SingleReader = true });

    // Queue changes with no hub call in hand (a fire attaching mid-turn): this service writes, the dispatcher tells.
    private readonly Channel<QueueChange> _queueChanges = Channel.CreateUnbounded<QueueChange>(
        new UnboundedChannelOptions { SingleReader = true });

    // Bumped when who may see a topic changes, so a streaming reply re-asks only then (ChatHub.WhileTheyMaySee).
    // Kept past the stream's end: counted from nothing again, a change between two replies could not be told.
    private readonly ConcurrentDictionary<string, int> _audiences = new();
    private readonly Lock _streamLock = new();

    // chat-queue.md, "One order to the agent". One for every topic: each step is in memory.
    private readonly SemaphoreSlim _agentOrder = new(1, 1);

    // Buffer-and-write is one step and a join's take-buffer-and-subscribe is one, so a joiner misses
    // nothing and sees nothing twice.
    private readonly Lock _writeLock = new();

    // Turns whose stream a stop took and which have not ended: the agent may go on with one (a fire runs in a
    // conversation of its own), whose words and end are no part of a stream opened since. Under _writeLock.
    private readonly HashSet<string> _cutTurns = [];
    private bool _disposed;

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

        foreach (var stream in _streams.Values)
        {
            stream.Channel.Complete();
        }
    }
}