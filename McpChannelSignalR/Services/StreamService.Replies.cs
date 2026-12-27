using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

public sealed partial class StreamService
{
    public async Task<bool> WriteReplyAsync(SendReplyParams p)
    {
        var conversationId = p.ConversationId;
        var content = p.Content;
        var contentType = p.ContentType;
        var isComplete = p.IsComplete;
        var messageId = p.MessageId;

        // No live session: delivered by persistence alone (ADR-0035), so the miss is quiet.
        var topicId = sessionService.GetTopicIdByConversationId(conversationId);
        if (topicId is null)
        {
            logger.LogDebug(
                "WriteReply: no live session for conversation {ConversationId}; delivering by persistence alone",
                conversationId);
            return false;
        }

        // The agent's message id (AgentResponseUpdate.MessageId) groups chunks into one bubble.
        var effectiveMessageId = messageId ?? topicId;

        var message = contentType switch
        {
            ReplyContentType.Text => new ChatStreamMessage { Content = content, MessageId = effectiveMessageId },
            ReplyContentType.Reasoning => new ChatStreamMessage { Reasoning = content, MessageId = effectiveMessageId },
            ReplyContentType.Error => new ChatStreamMessage { Error = content, IsComplete = true },
            ReplyContentType.StreamComplete => new ChatStreamMessage { IsComplete = true, MessageId = effectiveMessageId },
            ReplyContentType.ToolCall or ReplyContentType.ToolResult => ToolStepOf(content) is { } step
                ? new ChatStreamMessage { Tools = [step], MessageId = effectiveMessageId }
                : null,
            _ => new ChatStreamMessage { Content = content, MessageId = effectiveMessageId }
        };

        if (message is null)
        {
            logger.LogWarning("WriteReply: a {ContentType} for {TopicId} that is no tool step was dropped", contentType, topicId);
            return false;
        }

        message = message with { AgentInitiated = p.AgentInitiated == true };
        if (HeldForSteer(topicId, p.TurnKey, message, isComplete))
        {
            return true;
        }

        // A steer drawn together with others ends under its own key after their one answer: counted, not drawn.
        var streamed = (contentType == ReplyContentType.StreamComplete && isComplete && IsJoined(topicId, p.TurnKey))
                       || WriteOfItsTurn(topicId, message, p);

        // Counting a refused turn's Error too would start two queued turns at once (chat-queue.md). One that is not on
        // the stream ends nothing there: a stream running now is another turn's.
        if (!isComplete || !streamed)
        {
            return streamed;
        }

        if (contentType is not ReplyContentType.StreamComplete)
        {
            await WriteMessageAsync(topicId, new ChatStreamMessage
            {
                IsComplete = true, MessageId = effectiveMessageId, AgentInitiated = message.AgentInitiated
            });
        }

        CompleteStream(topicId, agentStarted: p.AgentInitiated == true, p.TurnKey);
        return true;
    }

    // False for a turn that is not the running stream's: one a stop cut, or a fire that was never announced on it.
    private bool WriteOfItsTurn(string topicId, ChatStreamMessage message, SendReplyParams p)
    {
        lock (_writeLock)
        {
            if (p.TurnKey is { } key && !IsCarried(topicId, key, aFires: p.AgentInitiated == true))
            {
                logger.LogDebug("WriteReply: turn {TurnKey} is not on topicId {TopicId}'s stream", key, topicId);
                if (p.IsComplete)
                {
                    _cutTurns.Remove(key);
                }

                return false;
            }

            return Write(topicId, message);
        }
    }

    // A person's turn has no key the hub knows before its first word. A fire's has none either, but was announced.
    private bool IsCarried(string topicId, string key, bool aFires)
    {
        if (_cutTurns.Contains(key))
        {
            return false;
        }

        // ReSharper disable once InconsistentlySynchronizedField
        var stream = _streams.GetValueOrDefault(topicId);
        if (aFires && stream?.Turns.Contains(key) != true)
        {
            if (stream is not { Announced: > 0 })
            {
                _cutTurns.Add(key);
                return false;
            }

            stream.Announced--;
        }

        stream?.Turns.Add(key);
        return true;
    }

    private void Carries(string topicId, string turnKey)
    {
        lock (_writeLock)
        {
            _streams.GetValueOrDefault(topicId)?.Turns.Add(turnKey);
        }
    }

    private static ToolCallStep? ToolStepOf(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<ToolCallStep>(content, ChannelProtocol.SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool IsJoined(string topicId, string? turnKey)
    {
        if (turnKey is null)
        {
            return false;
        }

        lock (_streamLock)
        {
            return RunningOf(topicId)?.Joined.Contains(turnKey) == true;
        }
    }

    // Names every id the last stop handed back: a steer among them may wait at the agent, which would run it.
    public ReplyReceipt ReceiptFor(SendReplyParams p)
    {
        if (!p.IsComplete || sessionService.GetTopicIdByConversationId(p.ConversationId) is not { } topicId)
        {
            return ReplyReceipt.None;
        }

        lock (_streamLock)
        {
            var topic = _topics.GetValueOrDefault(topicId);
            var receipt = topic?.LastStopped is { } stopped ? new ReplyReceipt(stopped.Ids) : ReplyReceipt.None;
            return topic?.Running?.DrawnTogether is { EndedBy: { } endedBy } drawn && endedBy == p.TurnKey
                ? receipt with { SteeredTogether = drawn.Keys }
                : receipt;
        }
    }

    // A reply under a not-yet-started steer's key is its early answer, not part of the reply still streaming.
    private bool HeldForSteer(string topicId, string? turnKey, ChatStreamMessage message, bool isComplete)
    {
        if (turnKey is null || !_waitingSteerKeys.ContainsKey(turnKey))
        {
            return false;
        }

        lock (_streamLock)
        {
            if (RunningOf(topicId)?.Steers.FirstOrDefault(s => s.Message.Id == turnKey) is not { } steer)
            {
                return false;
            }

            steer.Held.Add(message);
            steer.Answered |= isComplete;
            return true;
        }
    }
}