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

    // What a joining page draws of the running turn before the stream carries it. Under _streamLock.
    private void Prompted(string topicId, string prompt, string? senderId)
    {
        _currentPrompts[topicId] = prompt;
        if (senderId is not null)
        {
            _currentSenderIds[topicId] = senderId;
        }
    }

    private void Unprompted(string topicId)
    {
        _currentPrompts.TryRemove(topicId, out _);
        _currentSenderIds.TryRemove(topicId, out _);
    }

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

            var (live, carried) = Join(topicId, stream.Channel);
            return (live, seen?.Since(carried) ?? carried);
        }
    }

    public Task WriteMessageAsync(
        string topicId,
        ChatStreamMessage message)
    {
        Write(topicId, message);
        return Task.CompletedTask;
    }

    private void Write(string topicId, ChatStreamMessage message)
    {
        lock (_writeLock)
        {
            // ReSharper disable once InconsistentlySynchronizedField
            if (!_streams.TryGetValue(topicId, out var stream))
            {
                // No stream: the same designed miss as WriteReplyAsync's.
                logger.LogDebug("WriteMessage: no stream on topicId {TopicId}", topicId);
                return;
            }

            stream.Written.Add(message);
            stream.Channel.Write(message);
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

    // A send joining another's stream (a shared topic) reads only its own wire, so it gets what came before.
    public (ChannelReader<ChatStreamMessage> Live, IReadOnlyList<ChatStreamMessage> Carried) Join(
        string topicId, BroadcastChannel<ChatStreamMessage> channel)
    {
        lock (_writeLock)
        {
            return (channel.Subscribe(), WrittenOn(topicId));
        }
    }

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
    // is the running turn, its person's to steer (`actsFor`: none for a fire nobody vouched for).
    public StreamKey AttachTurn(string topicId, string prompt, string? sender, Account? actsFor)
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

        _currentPrompts.TryGetValue(topicId, out var currentPrompt);
        _currentSenderIds.TryGetValue(topicId, out var currentSenderId);

        var messages = stream.Written.GetAll();
        var lastMessageId = messages.LastOrDefault()?.MessageId ?? string.Empty;

        return new StreamState(true, messages, lastMessageId, currentPrompt, currentSenderId, stream.Number);
    }

    private IReadOnlyList<ChatStreamMessage> WrittenOn(string topicId) =>
        _streams.TryGetValue(topicId, out var stream) ? stream.Written.GetAll() : [];

    // The stream's end, with everything kept beside it. Under _streamLock.
    private void CloseStream(string topicId)
    {
        if (_streams.TryRemove(topicId, out var stream))
        {
            stream.Channel.Complete();
        }

        Unprompted(topicId);
        _audiences.TryRemove(topicId, out _);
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