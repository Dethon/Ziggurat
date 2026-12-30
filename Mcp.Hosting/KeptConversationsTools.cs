using System.ComponentModel;
using System.Text.Json;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Mcp.Hosting;

// What a server that keeps something of each conversation answers the agent's sweep with: the
// conversations it keeps anything of, and the end of one. Behind the call-token gate like every
// tool, and answered only to a call the agent signed for nobody as part of no conversation: its own
// housekeeping. A turn's call and a built app's page's both carry their conversation, so neither a
// model nor a page reaches them even were one to name them (the agent also strips them from every
// tool list, ThreadSession).
// The server never judges a conversation gone: it does not know which exist.
[McpServerToolType]
public sealed class KeptConversationsTools(IKeptConversations kept)
{
    public const string NotTheSweep = "refused: this is the agent's own housekeeping, not a conversation's call";

    private static bool IsTheSweep(RequestContext<CallToolRequestParams> call) =>
        call.Identity is { IsNobody: true } && call.Turn is null;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = ChannelProtocol.ListKeptConversationsTool)]
    [Description("List the conversations this server keeps anything of — for the agent's sweep")]
    public async Task<string> List(RequestContext<CallToolRequestParams> call, CancellationToken ct) =>
        IsTheSweep(call)
            ? JsonSerializer.Serialize((await kept.ListAsync(ct)).Select(one => new Listed(one.Conversation.Conversation, one.Household)), _json)
            : NotTheSweep;

    [McpServerTool(Name = ChannelProtocol.DropConversationTool)]
    [Description("End what runs for one conversation and remove what is kept of it — for the agent's sweep")]
    public async Task<string> Drop(
        [Description("The conversation's agent")] string agentId,
        [Description("The conversation's id")] string conversationId,
        RequestContext<CallToolRequestParams> call,
        CancellationToken ct,
        [Description("The household it was listed with, if any")] string? household = null)
    {
        if (!IsTheSweep(call))
        {
            return NotTheSweep;
        }

        if (ConversationKey.TryOf(agentId, conversationId) is not { } key)
        {
            return "refused: that names no conversation";
        }

        await kept.DropAsync(key, household, ct);
        return "dropped";
    }

    // Spelled out rather than the delegation's short claim names: this is read by the sweep, not signed.
    private sealed record Listed(string AgentId, string ConversationId, string? Household)
    {
        public Listed(ConversationRef conversation, string? household) : this(conversation.AgentId, conversation.ConversationId, household)
        {
        }
    }
}

public static class KeptConversationsExtensions
{
    public static IMcpServerBuilder AddKeptConversations(
        this IMcpServerBuilder builder, Func<IServiceProvider, IKeptConversations> kept)
    {
        builder.Services.AddSingleton(kept);
        return builder.WithTools<KeptConversationsTools>();
    }
}