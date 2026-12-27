using System.ComponentModel;
using Domain.Conversations;
using Domain.DTOs.Channel;
using McpChannelSignalR.Services;
using ModelContextProtocol.Server;

namespace McpChannelSignalR.McpTools;

[McpServerToolType]
public sealed class SettleStopTool
{
    [McpServerTool(Name = ChannelProtocol.SettleStopTool)]
    [Description("Tell every page of a conversation that what a stop cut is in its history now")]
    public static async Task<string> McpRun(
        [Description("The conversation stopped")] string conversationId,
        [Description("Agent identifier")] string agentId,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        if (ConversationIdentity.Parse(conversationId) is { } conversation)
        {
            await services.GetRequiredService<StopNews>().TellSettledAsync(agentId, conversation, cancellationToken);
        }

        return "settled";
    }
}