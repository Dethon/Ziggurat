using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// How many objects a channel server keeps that fire at one of a household's agents: Sugary's glucose
// watches, its own Home Assistant server's watches. The accounts service asks the running agent, which
// alone holds a connection to every such server, before it lets that agent be removed. Under /internal,
// which the proxy never routes, behind the agent API's secret.
public static class AgentFires
{
    public const string Path = "/internal/agent-fires";
    public const string Route = "/{tenantId}/{channelId}/{agentId}";

    public static string For(string tenantId, string channelId, string agentId) =>
        $"{Path}/{Uri.EscapeDataString(tenantId)}/{Uri.EscapeDataString(channelId)}/{Uri.EscapeDataString(agentId)}";
}

// Null: the server could not be asked just now, or did not say which agent something fires at. Never none.
[PublicAPI]
public sealed record AgentFireCount(int? Count);