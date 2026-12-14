using System.Threading.Channels;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

public sealed partial class StreamService
{
    // Under the lock, or a concurrent CompleteStream could hand back a completed channel.
    public (BroadcastChannel<ChatStreamMessage> Channel, CancellationToken Token) GetOrCreateStream(
        string topicId,
        string currentPrompt,
        string? currentSenderId,
        CancellationToken parentToken)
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

            if (_responseChannels.TryGetValue(topicId, out var existingChannel))
            {
                _currentPrompts[topicId] = currentPrompt;
                if (currentSenderId is not null)
                {
                    _currentSenderIds[topicId] = currentSenderId;
                }

                if (_cancellationTokens.TryGetValue(topicId, out var existingCts))
                {
                    return (existingChannel, existingCts.Token);
                }

                var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
                _cancellationTokens[topicId] = linkedCts;
                return (existingChannel, linkedCts.Token);
            }

            var broadcastChannel = new BroadcastChannel<ChatStreamMessage>();
            _responseChannels[topicId] = broadcastChannel;
            TopicOf(topicId).Running = new RunningQueue(new StreamKey(topicId, ++_lastStreamId));

            _streamBuffers.TryRemove(topicId, out _);

            _currentPrompts[topicId] = currentPrompt;
            if (currentSenderId is not null)
            {
                _currentSenderIds[topicId] = currentSenderId;
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            _cancellationTokens[topicId] = cts;

            return (broadcastChannel, cts.Token);
        }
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
            if (!_responseChannels.TryGetValue(topicId, out var channel))
            {
                return null;
            }

            var (live, carried) = Join(topicId, channel);
            return (live, seen?.Since(carried) ?? carried);
        }
    }

    public IAsyncEnumerable<ChatStreamMessage>? SubscribeToStream(
        string topicId,
        CancellationToken cancellationToken)
    {
        // ReSharper disable once InconsistentlySynchronizedField
        return !_responseChannels.TryGetValue(topicId, out var channel)
            ? null
            : channel.Subscribe().ReadAllAsync(cancellationToken);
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
            if (!_responseChannels.TryGetValue(topicId, out var channel))
            {
                // No stream: the same designed miss as WriteReplyAsync's.
                logger.LogDebug("WriteMessage: topicId {TopicId} not found in _responseChannels", topicId);
                return;
            }

            _streamBuffers.GetOrAdd(topicId, _ => new StreamBuffer()).Add(message);
            channel.Write(message);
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
            if (_responseChannels.TryGetValue(topicId, out var channel))
            {
                channel.Write(AsQuestionChunk(topicId, question));
            }
        }
    }

    // Under the id of the message the stream last wrote (ChatStreamMessage.Question).
    public ChatStreamMessage AsQuestionChunk(string topicId, QuestionAskedMessage question) => new()
    {
        Question = question,
        MessageId = _streamBuffers.TryGetValue(topicId, out var buffer) ? buffer.LastMessageId : null
    };

    // A send joining another's stream (a shared topic) reads only its own wire, so it gets what came before.
    public (ChannelReader<ChatStreamMessage> Live, IReadOnlyList<ChatStreamMessage> Carried) Join(
        string topicId, BroadcastChannel<ChatStreamMessage> channel)
    {
        lock (_writeLock)
        {
            var carried = _streamBuffers.TryGetValue(topicId, out var buffer) ? buffer.GetAll() : [];
            return (channel.Subscribe(), carried);
        }
    }

    public void CancelStream(string topicId)
    {
        lock (_streamLock)
        {
            if (_cancellationTokens.TryRemove(topicId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }

            if (_responseChannels.TryRemove(topicId, out var channel))
            {
                channel.Complete();
            }

            CleanupStreamState(topicId);
        }
    }

    public int AudienceOf(string topicId) => _audiences.GetValueOrDefault(topicId);

    public void AudienceChanged(string topicId) => _audiences.AddOrUpdate(topicId, 1, (_, version) => version + 1);

    public bool IsStreaming(string topicId)
    {
        lock (_streamLock)
        {
            return _responseChannels.ContainsKey(topicId);
        }
    }

    // A turn the agent announces, a fire's, counted as a turn of the topic's stream. Opening the stream it
    // is the running turn, its person's to steer (`actsFor`: none for a fire nobody vouched for).
    public void AttachTurn(string topicId, string prompt, string? sender, Account? actsFor)
    {
        lock (_streamLock)
        {
            var opened = !_responseChannels.ContainsKey(topicId);
            GetOrCreateStream(topicId, prompt, sender, CancellationToken.None);
            var running = RunningOf(topicId)!;
            if (opened)
            {
                running.Runs(actsFor, aFire: true);
            }

            running.AddPending();
        }
    }

    public bool TryIncrementPending(string topicId)
    {
        lock (_streamLock)
        {
            if (!_responseChannels.ContainsKey(topicId))
            {
                return false;
            }

            RunningOf(topicId)!.AddPending();
            return true;
        }
    }

    public StreamState? GetStreamState(string topicId)
    {
        // ReSharper disable once InconsistentlySynchronizedField
        var isProcessing = _responseChannels.ContainsKey(topicId);
        _currentPrompts.TryGetValue(topicId, out var currentPrompt);
        _currentSenderIds.TryGetValue(topicId, out var currentSenderId);

        if (!_streamBuffers.TryGetValue(topicId, out var buffer))
        {
            return isProcessing ? new StreamState(true, [], string.Empty, currentPrompt, currentSenderId) : null;
        }

        var messages = buffer.GetAll();
        var lastMessageId = messages.LastOrDefault()?.MessageId ?? string.Empty;

        return new StreamState(isProcessing, messages, lastMessageId, currentPrompt, currentSenderId);
    }

    private void CleanupStreamState(string topicId)
    {
        _streamBuffers.TryRemove(topicId, out _);
        _currentPrompts.TryRemove(topicId, out _);
        _currentSenderIds.TryRemove(topicId, out _);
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

        if (_cancellationTokens.TryRemove(topicId, out var cts))
        {
            cts.Dispose();
        }
    }
}