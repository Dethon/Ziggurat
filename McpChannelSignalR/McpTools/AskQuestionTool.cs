using System.ComponentModel;
using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using McpChannelSignalR.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpChannelSignalR.McpTools;

[McpServerToolType]
public sealed class AskQuestionTool
{
    [McpServerTool(Name = ChannelProtocol.AskQuestionTool)]
    [Description("Ask the turn's person the model's question and wait for their answer")]
    public static async Task<string> McpRun(
        [Description("The question's own id, by which it is answered")] string questionId,
        [Description("Conversation ID")] string conversationId,
        [Description("The question, as the person reads it")] string question,
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        [Description("Answers offered beside words of their own")] IReadOnlyList<string>? choices = null,
        CancellationToken cancellationToken = default)
    {
        // Whose question it is, from the turn the agent stamps on this hop: only that account answers.
        var asker = Principal.Of(context.Turn)?.Account;
        var answer = await services.GetRequiredService<IApprovalService>().AskQuestionAsync(
            new AskQuestionParams
            {
                QuestionId = questionId,
                ConversationId = conversationId,
                Question = question,
                Choices = choices ?? []
            },
            asker,
            cancellationToken,
            context.Turn?.AgentId);

        return JsonSerializer.Serialize(answer, ChannelProtocol.SerializerOptions);
    }
}