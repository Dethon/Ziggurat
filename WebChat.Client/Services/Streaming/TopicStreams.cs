using Domain.DTOs.WebChat;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;

namespace WebChat.Client.Services.Streaming;

public enum TopicStreamPhase
{
    None,
    Resuming,
    Streaming
}

// What a topic's stream currently is, for a caller that needs to ask rather than write.
// Stream is the loop pulling chunks off the wire; Completion finishes when the topic stream
// ends, which is the earlier of the two when the stop button or a delete ended it.
public sealed record TopicStreamSnapshot(
    TopicStreamPhase Phase,
    Task? Stream,
    Task? Completion,
    ChatMessageModel? Message,
    string? CurrentMessageId)
{
    public static TopicStreamSnapshot None { get; } = new(TopicStreamPhase.None, null, null, null, null);

    public bool HasStream => Phase is not TopicStreamPhase.None;

    public bool IsResuming => Phase is TopicStreamPhase.Resuming;

    public bool IsStreaming => Phase is TopicStreamPhase.Streaming;

    // The page shows a reply as running here. A resume that asks without having been told of one does not.
    public bool IsShown { get; init; }

    // The reply's wire was lost and nothing reads it: still in flight, until a resume takes it up or
    // finds it over.
    public bool AwaitsItsWire { get; init; }
}

// A topic stream is a topic's one reply in flight, from the resume that took it up to its single
// ending. This module holds one record per topic and is the only thing that moves a
// topic between having no stream, resuming and streaming. It is also the only writer of the
// streaming slice of state, which is the projection it publishes for rendering — see
// docs/adr/0017.
//
// It keeps what the reply has written of a message only while the page has no message for it. One the page
// shows is the page's (PageConversation), and what the wire adds to it goes there: the stream's own copy of a
// message was a second one, and each time the two were joined the half one of them lacked was lost.
//
// A stream whose wire was lost (a phone's socket, dead when its page comes back) has not ended: the
// reply goes on at the hub, and a page that drew it as over drew it live again a moment later. It stays
// the topic's stream with nobody reading it — what it wrote kept as messages, the projection still
// streaming — until a resume claims it, which either takes it up or, finding nothing, ends it. The stop
// button and a delete end it as they end any stream.
public sealed class TopicStreams(IDispatcher dispatcher, MessagesStore messagesStore)
{
    private readonly Dictionary<string, TopicStream> _byTopic = [];
    private readonly Lock _lock = new();

    // The hub numbers a topic's streams, the later the greater. The latest this page has asked after, and one it was
    // told of since, which it asks after once whoever holds the topic lets go.
    private readonly Dictionary<string, long> _askedAfter = [];
    private readonly Dictionary<string, long> _startedSince = [];

    // A resume claims the topic before it knows whether there is anything to resume, so two
    // reconnects in a row cannot both decide to resume the same reply. Null means the topic already has a stream:
    // the caller then holds nothing, and holding nothing is the only way to be unable to read a second reply over a
    // live one. A stream waiting for its wire is the one thing a resume claims from another: its lease is over, and
    // the topic goes on being shown as streaming while the resume asks.
    public StreamLease? TryBeginResume(string topicId) => TryClaim(topicId, toldOfAStart: false, started: null);

    // The same for a reply the hub said has started, which is shown as running from that word on: what it has
    // written takes round trips to ask after, and the person may stop it meanwhile.
    public StreamLease? TryBeginFollowing(string topicId, long? started) => TryClaim(topicId, toldOfAStart: true, started);

    private StreamLease? TryClaim(string topicId, bool toldOfAStart, long? started)
    {
        TopicStream? waiting;
        StreamLease lease;
        lock (_lock)
        {
            waiting = _byTopic.GetValueOrDefault(topicId);
            if (waiting is { AwaitsItsWireAs: null })
            {
                return null;
            }

            lease = new StreamLease(this, topicId);
            _byTopic[topicId] = new TopicStream(lease)
            {
                Phase = TopicStreamPhase.Resuming,
                Shown = toldOfAStart || waiting is not null
            };

            // The hub is asked from here on, so what it answers covers every start told of so far.
            _startedSince.Remove(topicId, out var since);
            AskedAfter(topicId, Math.Max(since, started ?? 0));
        }

        waiting?.Lease.MarkEnded();
        if (toldOfAStart && waiting is null)
        {
            dispatcher.Dispatch(new StreamStarted(topicId));
        }

        return lease;
    }

    // Under _lock.
    private void AskedAfter(string topicId, long stream) =>
        _askedAfter[topicId] = Math.Max(_askedAfter.GetValueOrDefault(topicId), stream);

    // The hub says a reply started on the topic: `started` numbers its stream, null from a hub that did not say. True
    // when that is seen to: it is one this page has asked after already, or whoever holds the topic is told so and
    // asks once it is done (Complete), since what it reads, or the answer it is waiting for, may be from before.
    // False leaves it to the caller to follow.
    public bool ToldOfAStart(string topicId, long? started)
    {
        TopicStream? holder;
        var nowShown = false;
        lock (_lock)
        {
            holder = _byTopic.GetValueOrDefault(topicId);
            if (holder is { AwaitsItsWireAs: not null })
            {
                return false;
            }

            if (started is { } stream && stream <= _askedAfter.GetValueOrDefault(topicId))
            {
                return true;
            }

            if (holder is null)
            {
                return false;
            }

            _startedSince[topicId] = Math.Max(_startedSince.GetValueOrDefault(topicId), started ?? 0);
            if (!holder.Shown)
            {
                holder.Shown = nowShown = true;
            }
        }

        if (nowShown)
        {
            dispatcher.Dispatch(new StreamStarted(topicId));
        }

        return true;
    }

    // A reply the device's copy of a conversation shows half-written: in flight as far as this page knows,
    // with nobody reading it, exactly as one whose wire was lost. A topic already held is left to its holder.
    public void ShowAwaitingItsWire(StoredTopic topic)
    {
        lock (_lock)
        {
            if (!_byTopic.TryAdd(topic.TopicId, new TopicStream(new StreamLease(this, topic.TopicId))
            {
                Phase = TopicStreamPhase.Streaming,
                Shown = true,
                AwaitsItsWireAs = topic
            }))
            {
                return;
            }
        }

        dispatcher.Dispatch(new StreamStarted(topic.TopicId));
    }

    // The topics whose replies wait for a wire, for whoever becomes able to ask about them: as their
    // readers held them, since the list a page holds by then may not have their rows (becoming live
    // again starts it from its first page).
    public IReadOnlyList<StoredTopic> AwaitingTheirWire
    {
        get
        {
            lock (_lock)
            {
                return _byTopic.Values.Select(stream => stream.AwaitsItsWireAs).OfType<StoredTopic>().ToList();
            }
        }
    }

    // The resume found a reply in progress: the same record becomes the stream, in place, and the reply is
    // drawn as far as the hub says it got, the message it is still writing in the live buffer where the page
    // has none for it. This happens before the resume has a wire to read, because attaching to one waits for
    // the reply's next chunk and between chunks — a tool call, a slow first token — that can be minutes away.
    // What the server already said the reply had written is showable now.
    public bool TryShowResumed(StreamLease lease, ReplyResumed resumed)
    {
        var live = messagesStore.State.For(lease.TopicId).LeftToTheLiveBuffer(resumed);
        lock (_lock)
        {
            if (Held(lease) is not { Phase: TopicStreamPhase.Resuming } stream)
            {
                return false;
            }

            stream.Phase = TopicStreamPhase.Streaming;
            stream.Shown = true;
            if (resumed.State.Stream is { } followed)
            {
                AskedAfter(lease.TopicId, followed);
            }

            // Told of while the hub was being asked: the reply it answered with, unless a later one by number.
            if (_startedSince.GetValueOrDefault(lease.TopicId) <= (resumed.State.Stream ?? long.MaxValue))
            {
                _startedSince.Remove(lease.TopicId);
            }

            stream.Message = live;
            stream.CurrentMessageId = live.MessageId;
        }

        dispatcher.Dispatch(new StreamStarted(lease.TopicId));
        dispatcher.Dispatch(resumed);
        if (live.HasContent)
        {
            Publish(lease.TopicId, live);
        }

        resumed.State.BufferedMessages.OrderBy(chunk => chunk.SequenceNumber).ToList()
            .ForEach(chunk => TellAgain(lease.TopicId, chunk, live));

        return true;
    }

    // What one chunk of the stream's state says to whoever follows the reply: the wire carries only what came after.
    private void TellAgain(string topicId, ChatStreamMessage chunk, ChatMessageModel live)
    {
        var said = chunk.ToChatMessageModel();
        if (chunk.UserMessage is not null)
        {
            dispatcher.Dispatch(new TurnAsked(topicId, said));
        }
        else if (chunk is { IsComplete: true, Error: null })
        {
            dispatcher.Dispatch(new TurnEnded(topicId, chunk.AgentInitiated));
        }
        else if (said.HasContent
                 && (live.HasContent && live.MessageId == said.MessageId
                     ? live
                     : messagesStore.State.For(topicId).Shown(said.MessageId)) is { } grown)
        {
            dispatcher.Dispatch(new ReplyGrew(topicId, grown, chunk.AgentInitiated));
        }
    }

    // The loop that reads the wire, on the stream a resume is already showing. Opening one and
    // reading it are two moments for a resume, so they are two calls.
    public void Read(StreamLease lease, Func<StreamLease, Task> run) => Attach(lease, run);

    public TopicStreamSnapshot Snapshot(string topicId)
    {
        lock (_lock)
        {
            return _byTopic.TryGetValue(topicId, out var stream)
                ? new TopicStreamSnapshot(
                    stream.Phase,
                    stream.Stream,
                    stream.Lease.Completion,
                    stream.Message,
                    stream.CurrentMessageId)
                { IsShown = stream.Shown, AwaitsItsWire = stream.AwaitsItsWireAs is not null }
                : TopicStreamSnapshot.None;
        }
    }

    // The verbs below are for callers that legitimately touch a topic stream without having
    // opened it: another person's message, the stop button, a topic being deleted. Each does
    // nothing on a topic with no reply in flight, which is where "a chunk for an idle topic" is
    // answered, once.

    // Closing off the half-written bubble does not end the message: the reply can carry on writing the same
    // id, and goes on in the bubble it left.
    public void FinalizeCurrent(string topicId) => CloseOffBubble(topicId, reader: null);

    // The same, by the reader of the stream itself.
    internal void CloseOffBubble(StreamLease lease) => CloseOffBubble(lease.TopicId, lease);

    private void CloseOffBubble(string topicId, StreamLease? reader)
    {
        ReplyWritten? written;
        lock (_lock)
        {
            written = (reader is null ? Streaming(topicId) : Streaming(Held(reader)))?.TakeWritten();
        }

        MoveToThePage(written);
    }

    public void End(string topicId)
    {
        TopicStream? stream;
        lock (_lock)
        {
            stream = _byTopic.GetValueOrDefault(topicId);
            _byTopic.Remove(topicId);
        }

        Close(stream);
    }

    // What one chunk says. It is more of the message it names: another's id closes off the one being written,
    // which the reply may come back to.
    internal void Append(StreamLease lease, ChatStreamMessage chunk)
    {
        // A chunk with nothing this page draws and no id (a kind from after this page) is no message: read as
        // one, it closed the message being written.
        var piece = chunk.ToChatMessageModel();
        if (piece is { MessageId: null, HasContent: false } && !chunk.IsComplete)
        {
            return;
        }

        var page = messagesStore.State.For(lease.TopicId);
        ReplyWritten? finished = null;
        ReplyWritten? onThePage = null;
        ChatMessageModel? live = null;
        var leavesTheBuffer = false;
        lock (_lock)
        {
            if (Streaming(Held(lease)) is not { } stream)
            {
                return;
            }

            if (stream.CurrentMessageId is { } current && piece.MessageId != current)
            {
                finished = stream.TakeWritten();
                stream.CurrentMessageId = null;
            }

            stream.CurrentMessageId ??= piece.MessageId;
            var before = stream.Message;
            stream.Message = before.Then(piece);
            if (page.Shows(stream.CurrentMessageId))
            {
                onThePage = stream.TakeWritten();
                leavesTheBuffer = before.HasContent;
            }
            else if (stream.Message.SaysMoreThan(before))
            {
                live = stream.Message;
            }
        }

        MoveToThePage(finished);
        MoveToThePage(onThePage, leavesTheBuffer);
        if (live is not null)
        {
            Publish(lease.TopicId, live);
        }

        if ((live ?? messagesStore.State.For(lease.TopicId).Shown(onThePage?.Piece.MessageId)) is { } grown)
        {
            dispatcher.Dispatch(new ReplyGrew(lease.TopicId, grown, chunk.AgentInitiated));
        }

        if (chunk.IsComplete)
        {
            dispatcher.Dispatch(new TurnEnded(lease.TopicId, chunk.AgentInitiated));
        }
    }

    internal void Asked(StreamLease lease, ChatMessageModel message)
    {
        lock (_lock)
        {
            if (Streaming(Held(lease)) is null)
            {
                return;
            }
        }

        dispatcher.Dispatch(new TurnAsked(lease.TopicId, message));
    }

    // True when the hub told of a later reply while this lease held the topic, which nobody has asked after.
    internal bool Complete(StreamLease lease)
    {
        TopicStream? stream;
        bool startedSince;
        lock (_lock)
        {
            startedSince = _startedSince.ContainsKey(lease.TopicId);
            stream = Held(lease);
            if (stream is not null)
            {
                _byTopic.Remove(lease.TopicId);
            }
        }

        Close(stream);
        return startedSince;
    }

    // The lease's wire was lost, or the resume holding it could not ask: the reply is not over. What it
    // wrote is kept as messages, as an ending keeps it, and the topic stays streaming with nobody
    // reading it. A resume that was showing nothing leaves nothing to wait for.
    internal void WireLost(StreamLease lease, StoredTopic topic)
    {
        TopicStream? stream;
        ReplyWritten? written;
        lock (_lock)
        {
            stream = Held(lease);
            if (stream is null)
            {
                return;
            }

            if (!stream.Shown)
            {
                _byTopic.Remove(lease.TopicId);
            }

            written = stream.TakeWritten();
            stream.Stream = null;
            if (stream.Shown)
            {
                stream.Phase = TopicStreamPhase.Streaming;
                stream.AwaitsItsWireAs = topic;
            }
        }

        if (!stream.Shown)
        {
            lease.MarkEnded();
            return;
        }

        MoveToThePage(written);
    }

    private void Attach(StreamLease lease, Func<StreamLease, Task> run)
    {
        var task = run(lease);
        lock (_lock)
        {
            var stream = Held(lease);
            if (stream is not null)
            {
                stream.Stream = task;
            }
        }
    }

    // Ending is one path whichever way it was reached: whatever the reply had written is kept
    // as a message, the topic goes back to having no stream, and the lease that opened it can
    // no longer do anything.
    private void Close(TopicStream? stream)
    {
        if (stream is null)
        {
            return;
        }

        // Shown rather than streaming: a resume that claimed a waiting stream and found its reply over
        // ends a topic the projection still shows as streaming.
        if (stream.Shown)
        {
            if (stream.TakeWritten() is { } written)
            {
                dispatcher.Dispatch(written);
            }

            dispatcher.Dispatch(new StreamCompleted(stream.Lease.TopicId));
        }

        stream.Lease.MarkEnded();
    }

    // The page takes a message before it leaves the live buffer, so it is never on neither.
    private void MoveToThePage(ReplyWritten? written, bool leavesTheBuffer = true)
    {
        if (written is null)
        {
            return;
        }

        dispatcher.Dispatch(written);
        if (leavesTheBuffer)
        {
            dispatcher.Dispatch(new ResetStreamingContent(written.TopicId));
        }
    }

    private void Publish(string topicId, ChatMessageModel message) => dispatcher.Dispatch(new StreamChunk(
        topicId, message.Content, message.Reasoning, message.Tools, message.MessageId));

    private TopicStream? Held(StreamLease lease) =>
        _byTopic.TryGetValue(lease.TopicId, out var stream) && ReferenceEquals(stream.Lease, lease)
            ? stream
            : null;

    private TopicStream? Streaming(string topicId) => Streaming(_byTopic.GetValueOrDefault(topicId));

    private static TopicStream? Streaming(TopicStream? stream) =>
        stream is { Phase: TopicStreamPhase.Streaming } ? stream : null;

    private sealed class TopicStream(StreamLease lease)
    {
        private static readonly ChatMessageModel _unwritten = new() { Role = "assistant" };

        public StreamLease Lease { get; } = lease;

        public TopicStreamPhase Phase { get; set; }

        // The projection shows the topic as streaming: from the stream's first showing to its ending,
        // across a lost wire and the resume that claims it.
        public bool Shown { get; set; }

        // Set while nobody reads it: its wire was lost, and it waits for a resume to claim it. The topic
        // as its reader held it, which is what a resume asks the hub as.
        public StoredTopic? AwaitsItsWireAs { get; set; }

        public Task? Stream { get; set; }

        // What the reply has written of the message it is on, while the page has none for it.
        public ChatMessageModel Message { get; set; } = _unwritten;

        public string? CurrentMessageId { get; set; }

        public ReplyWritten? TakeWritten()
        {
            if (!Message.HasContent)
            {
                return null;
            }

            var written = new ReplyWritten(Lease.TopicId, Message);
            Message = _unwritten;
            return written;
        }
    }
}