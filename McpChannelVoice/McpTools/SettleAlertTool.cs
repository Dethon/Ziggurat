using System.ComponentModel;
using Domain.DTOs.Channel;
using McpChannelVoice.Services;
using ModelContextProtocol.Server;

namespace McpChannelVoice.McpTools;

// An alert ringing here also rang on its people's channels and ended there. Dismissed, it stops here
// too; rung out, or shown to nobody, it goes on for its own rounds.
[McpServerToolType]
public sealed class SettleAlertTool
{
    [McpServerTool(Name = ChannelProtocol.SettleAlertTool)]
    [Description("Stop an alert on the satellites once one of its people has dismissed it on another channel")]
    public static string McpRun(
        [Description("The alert's own id")] string alertId,
        IServiceProvider services,
        [Description("Whether a person dismissed it, rather than it ringing out")] bool dismissed = false)
    {
        if (dismissed)
        {
            services.GetRequiredService<ActiveAlertRegistry>().DismissedOnAChannel(alertId);
        }

        return "settled";
    }
}