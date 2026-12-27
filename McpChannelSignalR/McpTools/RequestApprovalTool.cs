using System.ComponentModel;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using McpChannelSignalR.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpChannelSignalR.McpTools;

[McpServerToolType]
public sealed class RequestApprovalTool
{
    [McpServerTool(Name = ChannelProtocol.RequestApprovalTool)]
    [Description("Request tool approval from user")]
    public static async Task<string> McpRun(
        [Description("Conversation ID")] string conversationId,
        [Description("Tool requests to approve")] IReadOnlyList<ToolApprovalRequest> requests,
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        [Description("The question's own id, by which it is settled")] string? approvalId = null,
        CancellationToken cancellationToken = default)
    {
        var p = new RequestApprovalParams
        {
            ConversationId = conversationId,
            Requests = requests,
            ApprovalId = approvalId
        };

        var approvalService = services.GetRequiredService<IApprovalService>();

        // Whose question it is, from the turn the agent stamps on this hop: only that account answers.
        var asker = Principal.Of(context.Turn)?.Account;
        return await approvalService.RequestApprovalAsync(p, asker, cancellationToken);
    }
}