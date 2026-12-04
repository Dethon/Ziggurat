using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

// The push a stream's end sends phones. The topic's name and what the reply said ride on it, so a
// private topic's goes to its owner's devices alone, as its hub news does (TopicAudience); any other's
// to the space.
internal sealed class ReplyPush(
    IThreadStateStore threadStore, IPushNotificationService pushNotificationService, ILogger logger)
{
    private const string NoExcerpt = "The agent has finished responding";

    // Fire and forget: a failure is only logged.
    public void Send(ChannelSession session, string topicId, string spaceSlug, string? topicName,
        IReadOnlyList<ChatStreamMessage> carried) =>
        _ = SendPushNotificationAsync(session, topicId, spaceSlug, topicName, LastSaid(carried));

    // The reply's last words, not its reasoning, its tool calls or a person's message on the stream.
    private static string? LastSaid(IReadOnlyList<ChatStreamMessage> carried) =>
        carried
            .Reverse()
            .Where(m => m.UserMessage is null && !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => m.Content!.Excerpt(StreamService.PushExcerptLength))
            .FirstOrDefault(text => text.Length > 0);

    private async Task SendPushNotificationAsync(
        ChannelSession session, string topicId, string spaceSlug, string? topicName, string? said)
    {
        try
        {
            var notice = new PushNotice(
                topicName ?? "New response", said ?? NoExcerpt, $"/{spaceSlug}", new PushTopic(session.AgentId, topicId));
            var topic = await threadStore.GetTopicByChatIdAndThreadIdAsync(
                session.AgentId, session.ChatId, session.ThreadId);

            // A space is its household's: a topic recording none, or none held, has no phones to tell.
            if (topic?.TenantId is not { } household)
            {
                return;
            }

            if (topic is { IsPrivate: true, OwnerId: { } owner })
            {
                await pushNotificationService.SendToPersonAsync(new Account(household, owner), spaceSlug, notice);
                return;
            }

            await pushNotificationService.SendToSpaceAsync(household, spaceSlug, notice);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to send push notification for space {SpaceSlug}", spaceSlug);
        }
    }
}