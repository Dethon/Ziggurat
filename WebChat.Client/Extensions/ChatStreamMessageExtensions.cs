using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.Extensions;

public static class ChatStreamMessageExtensions
{
    // What one chunk of a stream says, as the page draws messages: a person's own, or a piece of a reply.
    public static ChatMessageModel ToChatMessageModel(this ChatStreamMessage chunk) =>
        chunk.UserMessage is { } sent
            ? new ChatMessageModel
            {
                Role = "user",
                Content = chunk.Content ?? "",
                CorrelationId = sent.CorrelationId,
                SenderId = sent.SenderId,
                SenderName = sent.SenderName,
                Timestamp = sent.Timestamp,
                Attachments = chunk.Attachments
            }
            : new ChatMessageModel
            {
                Role = "assistant",
                Content = chunk.Content ?? "",
                Reasoning = chunk.Reasoning is { Length: > 0 } thought ? thought : null,
                Tools = chunk.Tools is { Count: > 0 } calls ? calls : null,
                MessageId = chunk.MessageId is { Length: > 0 } id ? id : null,
                Timestamp = chunk.Timestamp
            };
}