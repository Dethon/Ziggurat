using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.Extensions;

public static class ChatHistoryMessageExtensions
{
    // The one place a history row becomes a bubble. Every reload — first open, reconnect,
    // stream resume — goes through here, so a field the transcript carries cannot be kept by
    // one path and dropped by another.
    public static ChatMessageModel ToChatMessageModel(this ChatHistoryMessage history) =>
        new()
        {
            MessageId = history.MessageId,
            Role = history.Role,
            Content = history.Content,
            CorrelationId = history.SentAs,
            SenderId = history.SenderId,
            SenderName = history.SenderName,
            Timestamp = history.Timestamp,
            Attachments = history.Attachments,
            IsError = history.IsError,
            ResponseFormat = history.ResponseFormat,
            EntryId = history.EntryId,
            IsKept = true,
            Versions = history.Versions,
            VersionsWithin = history.VersionsWithin,
            NoReply = history.NoReply,
            ToolsCalled = history.ToolsCalled,
            Steps = history.Steps,
            StepsAfter = history.StepsAfter,
            StepsOutlined = history.StepsOutlined,
            Model = history.Model,
            IsInterrupted = history.IsInterrupted,
            ContinuesPrevious = history.ContinuesPrevious
        };
}