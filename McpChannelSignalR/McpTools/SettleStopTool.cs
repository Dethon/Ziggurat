using System.ComponentModel;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using ModelContextProtocol.Server;

namespace McpChannelSignalR.McpTools;

[McpServerToolType]
public sealed class SettleStopTool
{
    // A topic deleted meanwhile, whose delete stopped its reply, has nobody left to tell.
    [McpServerTool(Name = ChannelProtocol.SettleStopTool)]
    [Description("Tell every page of a conversation that what a stop cut is in its history now")]
    public static async Task<string> McpRun(
        [Description("The conversation stopped")] string conversationId,
        [Description("Agent identifier")] string agentId,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        if (ConversationIdentity.Parse(conversationId) is { } conversation
            && await services.GetRequiredService<IThreadStateStore>().GetTopicByChatIdAndThreadIdAsync(
                agentId, conversation.ChatId, conversation.ThreadId, cancellationToken) is { } topic)
        {
            // The space its pages hear it in, which is another than its own once that was removed.
            services.GetRequiredService<SessionService>().TryGetSession(topic.TopicId, out var session);
            var space = session?.SpaceSlug ?? topic.SpaceSlug;
            await services.GetRequiredService<IHubNotificationSender>().SendToTopicAsync(
                topic, space, "OnStopSettled", new StopSettledNotification(topic.TopicId, space));
        }

        return "settled";
    }
}