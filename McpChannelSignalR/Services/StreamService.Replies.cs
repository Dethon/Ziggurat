using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// Replies arriving from the agent: written to the stream, held for a steer, or ending a turn.
public sealed partial class StreamService
{
    public async Task WriteReplyAsync(SendReplyParams p)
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
            return;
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
            return;
        }

        if (HeldForSteer(topicId, p.TurnKey, message, isComplete))
        {
            return;
        }

        // A steer drawn together with others ends under its own key after their one answer: counted, not drawn.
        if (!(contentType == ReplyContentType.StreamComplete && isComplete && IsJoined(topicId, p.TurnKey)))
        {
            await WriteMessageAsync(topicId, message);
        }

        // Counting a refused turn's Error too would start two queued turns at once (chat-queue.md).
        if (!isComplete)
        {
            return;
        }

        if (contentType is not (ReplyContentType.Error or ReplyContentType.StreamComplete))
        {
            await WriteMessageAsync(topicId, new ChatStreamMessage { IsComplete = true, MessageId = effectiveMessageId });
        }

        // An agent-started turn (a fire attached mid-turn) gives up its own place; it ends no steered turn.
        CompleteStream(topicId, startsSteers: p.AgentInitiated != true, p.TurnKey);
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

    // A turn's end is answered with every id the topic's last stop handed back: a steer among them may be
    // waiting at the agent, which would otherwise run it, and naming the never-sent rest costs nothing.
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

    // A reply under a not-yet-started steer's key is its early answer: kept on the steer, not written
    // into the reply still streaming.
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