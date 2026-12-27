using Domain.DTOs.Channel;
using Infrastructure.Agents.Mcp;

namespace Agent.App;

// What a household's watches still need an agent for, asked by the accounts service before it removes one.
public static class AgentFiresApi
{
    public static void MapAgentFires(this IEndpointRouteBuilder app, string sharedSecret) =>
        app.MapGroup(AgentFires.Path).RequireSharedSecret(sharedSecret).MapGet(AgentFires.Route, async (
            string tenantId, string channelId, string agentId, AgentFireCounter fires, CancellationToken ct) =>
            new AgentFireCount(await fires.CountAsync(tenantId, channelId, agentId, ct)));
}