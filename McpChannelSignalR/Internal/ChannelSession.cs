using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;

namespace McpChannelSignalR.Internal;

public record ChannelSession(string AgentId, long ChatId, long ThreadId, string? SpaceSlug = null, string? TopicName = null)
{
    public ConversationIdentity Identity => new(ChatId, ThreadId);

    // What the agent is told as the conversation's reply is stopped: to run nothing of what went back to its senders.
    public ChannelCancelNotification CancelOf(IReadOnlyList<QueuedMessage> handedBack) => new()
    {
        ConversationId = Identity.ConversationId,
        AgentId = AgentId,
        Timestamp = DateTimeOffset.UtcNow,
        ReturnedTurnKeys = [.. handedBack.Select(m => m.Id)]
    };
}

public static class ChannelSessionTopics
{
    // The stored topic a session's conversation belongs to, which says who may act on it: sessions are
    // this process's and every connection's, so one existing says nothing about who opened it. Null
    // for a conversation no topic holds yet.
    public static Task<TopicMetadata?> TopicOfAsync(this IThreadStateStore store, ChannelSession session) =>
        store.GetTopicByChatIdAndThreadIdAsync(session.AgentId, session.ChatId, session.ThreadId);
}