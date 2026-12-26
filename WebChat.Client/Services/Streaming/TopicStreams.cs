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

    // Which stream this was a snapshot of. A caller can do nothing with it but hand it back, so
    // "end the stream I saw" stays a question TopicStreams answers rather than a comparison a
    // caller writes.
    internal StreamLease? Of { get; init; }

    public bool HasStream => Phase is not TopicStreamPhase.None;

    public bool IsResuming => Phase is TopicStreamPhase.Resuming;

    public bool IsStreaming => Phase is TopicStreamPhase.Streaming;

    // The reply's wire was lost and nothing reads it: still in flight, until a resume takes it up or
    // finds it over.
    public bool AwaitsItsWire { get; init; }
}

// A topic stream is a topic's one reply in flight, from the send or resume that opened it to
// its single ending. This module holds one record per topic and is the only thing that moves a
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
// button, a delete and a send end it as they end any stream.
public sealed class TopicStreams(IDispatcher dispatcher, MessagesStore messagesStore)
{
    private readonly Dictionary<string, TopicStream> _byTopic = [];
    private readonly Lock _lock = new();

    // Null means the topic already has a stream. The caller then holds nothing, and holding
    // nothing is the only way to be unable to open a second reply over a live one.
    public StreamLease? TryOpen(string topicId, Func<StreamLease, Task> run)
    {
        StreamLease lease;
        lock (_lock)
        {
            if (_byTopic.ContainsKey(topicId))
            {
                return null;
            }

            lease = new StreamLease(this, topicId);
            _byTopic[topicId] = new TopicStream(lease)
            {
                Phase = TopicStreamPhase.Streaming,
                Shown = true,
                FromItsStart = true
            };
        }

        // StreamStarted resets the buffer, so it goes out before the first chunk can arrive.
        dispatcher.Dispatch(new StreamStarted(topicId));
        Attach(lease, run);
        return lease;
    }

    // A resume claims the topic before it knows whether there is anything to resume, so two
    // reconnects in a row cannot both decide to resume the same reply. A stream waiting for its wire is
    // the one thing a resume claims from another: its lease is over, and the topic goes on being shown
    // as streaming while the resume asks.
    public StreamLease? TryBeginResume(string topicId)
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
            _byTopic[topicId] = new TopicStream(lease) { Phase = TopicStreamPhase.Resuming, Shown = waiting is not null };
        }

        waiting?.Lease.MarkEnded();
        return lease;
    }

    // A reply reported started on a topic a resume is still asking about. That resume may already hold
    // the hub's answer from before the reply began, and nobody would ask again: the report is kept for
    // it, and whoever ends the resume with nothing found is told so (Complete). False when no resume
    // holds the topic, which leaves the report to its caller.
    public bool ToldOfAStartWhileResuming(string topicId)
    {
        lock (_lock)
        {
            if (_byTopic.GetValueOrDefault(topicId) is not { Phase: TopicStreamPhase.Resuming } stream)
            {
                return false;
            }

            stream.ToldOfAStart = true;
            return true;
        }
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
            stream.ToldOfAStart = false;
            stream.Message = live;
            stream.CurrentMessageId = live.MessageId;
        }

        dispatcher.Dispatch(new StreamStarted(lease.TopicId));
        dispatcher.Dispatch(resumed);
        if (live.HasContent)
        {
            Publish(lease.TopicId, live);
        }

        var carried = resumed.State.BufferedMessages.Select(chunk => chunk.MessageId).OfType<string>().ToHashSet();
        messagesStore.State.For(lease.TopicId).Messages
            .Where(m => m.Role == "assistant" && m.MessageId is { } id && carried.Contains(id))
            .Concat(live.HasContent ? [live] : [])
            .ToList()
            .ForEach(message => dispatcher.Dispatch(new ReplyGrew(lease.TopicId, message)));

        return true;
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
                { Of = stream.Lease, AwaitsItsWire = stream.AwaitsItsWireAs is not null }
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

    // Ends the stream a caller saw earlier, and only that one. A caller that has been away —
    // the send, over its round trip — may come back to a topic claimed since by a resume, which
    // takes no lock precisely so it can claim one; that reply is not this caller's to end.
    // Nothing was seen means nothing to end.
    public void EndIfUnchanged(string topicId, TopicStreamSnapshot seen)
    {
        TopicStream? stream;
        lock (_lock)
        {
            stream = _byTopic.GetValueOrDefault(topicId);
            if (stream is null || seen.Of is null || !ReferenceEquals(stream.Lease, seen.Of))
            {
                return;
            }

            _byTopic.Remove(topicId);
        }

        Close(stream);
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
                stream.FromItsStart = false;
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
            dispatcher.Dispatch(new ReplyGrew(lease.TopicId, grown));
        }
    }

    // True when a reply was reported started while this lease was a resume still asking.
    internal bool Complete(StreamLease lease)
    {
        TopicStream? stream;
        lock (_lock)
        {
            stream = Held(lease);
            if (stream is not null)
            {
                _byTopic.Remove(lease.TopicId);
            }
        }

        Close(stream);
        return stream is { ToldOfAStart: true };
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

        // A reply was reported started while this was a resume still asking (ToldOfAStartWhileResuming).
        public bool ToldOfAStart { get; set; }

        // What the reply has written of the message it is on, while the page has none for it.
        public ChatMessageModel Message { get; set; } = _unwritten;

        public string? CurrentMessageId { get; set; }

        // The wire says the message it is on from its first word: the first message of a stream opened by a
        // send. One a stream comes back to, or whose bubble was closed off, goes on from where it was.
        public bool FromItsStart { get; set; }

        public ReplyWritten? TakeWritten()
        {
            if (!Message.HasContent)
            {
                return null;
            }

            var written = new ReplyWritten(Lease.TopicId, Message, FromItsStart);
            Message = _unwritten;
            FromItsStart = false;
            return written;
        }
    }
}