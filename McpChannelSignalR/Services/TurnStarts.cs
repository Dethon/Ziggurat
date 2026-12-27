using Domain.Contracts;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// A turn starting on a topic's stream, told to whoever may see it, whoever started it. One in a topic somebody
// archived brings it back, and that is told first: a page that let the row go has nothing to follow the
// stream by. The agent's write as the turn ends would bring it back too, but not until then.
internal static class TurnStarts
{
    public static async Task TellTurnStartedAsync(
        this IHubNotificationSender sender, IThreadStateStore store, TopicMetadata? topic, StreamKey stream, string spaceSlug)
    {
        if (topic is { ArchivedByHand: true, TenantId: { } household }
            && await store.SetTopicArchivedAsync(household, topic.AgentId, topic.ChatId, topic.TopicId, archived: false)
                is { } back)
        {
            await sender.SendToTopicAsync(back, spaceSlug, "OnTopicChanged",
                new TopicChangedNotification(TopicChangeType.Updated, back.TopicId, back, spaceSlug));
        }

        await sender.SendToTopicAsync(
            topic, spaceSlug, "OnStreamStarted", new StreamStartedNotification(stream.TopicId, spaceSlug, stream.Number));
    }
}