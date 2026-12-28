using System.Threading.Channels;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

public sealed partial class StreamService
{
    // Under the lock, or a concurrent CompleteStream could hand back a completed channel.
    public BroadcastChannel<ChatStreamMessage> GetOrCreateStream(string topicId, string currentPrompt, string? currentSenderId)
    {
        lock (_streamLock)
        {
            // A stream a fire attaches to while it runs is nobody's to steer; pages are told so they stop offering Steer.
            if (RunningOf(topicId) is { RunningFor: not null } running)
            {
                running.Runs(null);
                _queueRevision++;
                QueueChanged(topicId);
            }

            var stream = _streams.TryGetValue(topicId, out var existing) ? existing : Open(topicId);
            Prompted(topicId, currentPrompt, currentSenderId);
            return stream.Channel;
        }
    }

    // Under _streamLock.
    private LiveStream Open(string topicId)
    {
        var opened = LiveStream.Open(++_lastStreamId);
        _streams[topicId] = opened;
        TopicOf(topicId).Running = new RunningQueue(new StreamKey(topicId, opened.Number));
        return opened;
    }

    // Under _streamLock.
    private void Prompted(string topicId, string words, string? senderId, string? sentAs = null) =>
        _prompts[topicId] = new Prompt(words, senderId ?? _prompts.GetValueOrDefault(topicId)?.SenderId, sentAs);

    private void Unprompted(string topicId) => _prompts.TryRemove(topicId, out _);

    // False after a stop (and maybe a new send) while a queued turn's sender was being vouched for.
    public bool IsRunning(StreamKey stream)
    {
        lock (_streamLock)
        {
            return RunningOn(stream) is not null;
        }
    }

    public (ChannelReader<ChatStreamMessage> Live, IReadOnlyList<ChatStreamMessage> Carried)? Join(
        string topicId, StreamSeen? seen = null)
    {
        lock (_writeLock)
        {
            // ReSharper disable once InconsistentlySynchronizedField
            if (!_streams.TryGetValue(topicId, out var stream) || (seen?.Stream is { } of && of != stream.Number))
            {
                return null;
            }

            var carried = stream.Written.GetAll();
            return (stream.Channel.Subscribe(), seen?.Since(carried) ?? carried);
        }
    }

    // Far longer than the round trips between a stream's state and its wire.
    private static readonly TimeSpan _keptOnceOver = TimeSpan.FromMinutes(1);

    // The end of a stream that was over before the page that had read its state could join it: without it the reply
    // would stay cut on that page, and look finished.
    public IReadOnlyList<ChatStreamMessage> RestOf(string topicId, StreamSeen seen) =>
        _justOver.TryGetValue(topicId, out var over)
        && over.Stream.Number == seen.Stream && time.GetUtcNow() - over.At < _keptOnceOver
            ? seen.Since(over.Stream.Written.GetAll())
            : [];

    // False where the topic has no stream to write it on.
    public Task<bool> WriteMessageAsync(
        string topicId,
        ChatStreamMessage message) => Task.FromResult(Write(topicId, message));

    private bool Write(string topicId, ChatStreamMessage message)
    {
        lock (_writeLock)
        {
            // ReSharper disable once InconsistentlySynchronizedField
            if (!_streams.TryGetValue(topicId, out var stream))
            {
                // No stream: the same designed miss as WriteReplyAsync's.
                logger.LogDebug("WriteMessage: no stream on topicId {TopicId}", topicId);
                return false;
            }

            stream.Written.Add(message);
            stream.Channel.Write(message);
            return true;
        }
    }

    // To the pages on the stream now, and never into its backlog: a question is no part of the reply,
    // and a page joining later is handed what is still pending (AsQuestionChunk). No stream is no page
    // to write to; the page that opens the topic asks what it waits on.
    public void WriteQuestion(string topicId, QuestionAskedMessage question)
    {
        lock (_writeLock)
        {
            // ReSharper disable once InconsistentlySynchronizedField
            if (_streams.TryGetValue(topicId, out var stream))
            {
                stream.Channel.Write(AsQuestionChunk(topicId, question));
            }
        }
    }

    // Under the id of the message the stream last wrote (ChatStreamMessage.Question).
    public ChatStreamMessage AsQuestionChunk(string topicId, QuestionAskedMessage question) => new()
    {
        Question = question,
        MessageId = _streams.TryGetValue(topicId, out var stream) ? stream.Written.LastMessageId : null
    };

    public void CancelStream(string topicId)
    {
        lock (_streamLock)
        {
            CloseStream(topicId);
        }
    }

    public int AudienceOf(string topicId) => _audiences.GetValueOrDefault(topicId);

    public void AudienceChanged(string topicId) => _audiences.AddOrUpdate(topicId, 1, (_, version) => version + 1);

    public bool IsStreaming(string topicId)
    {
        lock (_streamLock)
        {
            return _streams.ContainsKey(topicId);
        }
    }

    // A turn the agent announces, a fire's, counted as a turn of the topic's stream. Opening the stream it
    // is the running turn, its person's to steer (`actsFor`: none for a fire nobody vouched for). A fire's words are
    // the stream's only under the key it is announced with.
    public StreamKey AttachTurn(string topicId, string prompt, string? sender, Account? actsFor, string? turnKey)
    {
        lock (_streamLock)
        {
            var opened = !_streams.ContainsKey(topicId);
            GetOrCreateStream(topicId, prompt, sender);
            var running = RunningOf(topicId)!;
            if (opened)
            {
                running.Runs(actsFor, aFire: true);
            }

            running.AddPending();
            if (turnKey is not null)
            {
                Carries(topicId, turnKey);
            }

            return running.Stream;
        }
    }

    public StreamState? GetStreamState(string topicId)
    {
        // ReSharper disable once InconsistentlySynchronizedField
        if (!_streams.TryGetValue(topicId, out var stream))
        {
            return null;
        }

        var prompt = _prompts.GetValueOrDefault(topicId);
        var messages = stream.Written.GetAll();
        var lastMessageId = messages.LastOrDefault()?.MessageId ?? string.Empty;

        return new StreamState(true, messages, lastMessageId, prompt?.Words, prompt?.SenderId, stream.Number, prompt?.SentAs);
    }

    // Each lets go of those kept too long. One that carried nothing (a refused send's) takes no reply's place.
    private void KeepOnceOver(string topicId, LiveStream stream)
    {
        var now = time.GetUtcNow();
        _justOver.Where(over => now - over.Value.At >= _keptOnceOver).ToList().ForEach(over => _justOver.TryRemove(over));
        if (stream.Written.GetAll().Count > 0)
        {
            _justOver[topicId] = new OverStream(stream, now);
        }
    }

    private IReadOnlyList<ChatStreamMessage> WrittenOn(string topicId) =>
        _streams.TryGetValue(topicId, out var stream) ? stream.Written.GetAll() : [];

    // The stream's end, with everything kept beside it. Under _streamLock.
    private void CloseStream(string topicId)
    {
        if (_streams.TryGetValue(topicId, out var stream))
        {
            // Before it goes, so a page joining now finds it in one place or the other.
            KeepOnceOver(topicId, stream);
            _streams.TryRemove(topicId, out _);
            stream.Channel.Complete();
        }

        Unprompted(topicId);
        if (_topics.GetValueOrDefault(topicId) is { } topic)
        {
            if (topic.Running is { Waiting.Count: > 0 } or { Steers.Count: > 0 })
            {
                _queueRevision++;
            }

            topic.Running?.Steers.ForEach(steer => _waitingSteerKeys.TryRemove(steer.Message.Id, out _));

            topic.Running = null;
            DropIfEmpty(topicId, topic);
        }
    }
}