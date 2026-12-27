using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// The word to whoever may see a topic that what a stop cut of it is in its history now.
public sealed class StopNews(IThreadStateStore threads, SessionService sessions, IHubNotificationSender hub, ILogger<StopNews> logger)
{
    // For a reply already taken, which a failed telling must not have sent again.
    public async Task TellSettledOrLogAsync(string conversationId)
    {
        if (sessions.GetSessionByConversationId(conversationId) is not { } session)
        {
            return;
        }

        try
        {
            await TellSettledAsync(session.AgentId, session.Identity, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not tell conversation {ConversationId} that what a stop cut is kept", conversationId);
        }
    }

    // A topic deleted meanwhile, whose delete stopped its reply, has nobody left to tell.
    public async Task TellSettledAsync(string agentId, ConversationIdentity conversation, CancellationToken ct)
    {
        if (await threads.GetTopicByChatIdAndThreadIdAsync(agentId, conversation.ChatId, conversation.ThreadId, ct) is not { } topic)
        {
            return;
        }

        // The space its pages hear it in, which is another than its own once that was removed.
        sessions.TryGetSession(topic.TopicId, out var session);
        var space = session?.SpaceSlug ?? topic.SpaceSlug;
        await hub.SendToTopicAsync(topic, space, "OnStopSettled", new StopSettledNotification(topic.TopicId, space));
    }
}