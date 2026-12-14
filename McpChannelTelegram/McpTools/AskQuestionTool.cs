using System.ComponentModel;
using System.Text.Json;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using McpChannelTelegram.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpChannelTelegram.McpTools;

[McpServerToolType]
public sealed class AskQuestionTool
{
    [McpServerTool(Name = ChannelProtocol.AskQuestionTool)]
    [Description("Ask the turn's person the model's question and wait for their answer")]
    public static Task<string> McpRun(
        [Description("The question's own id, by which it is answered")] string questionId,
        [Description("Conversation ID in format chatId:threadId")] string conversationId,
        [Description("The question, as the person reads it")] string question,
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        [Description("Answers offered beside words of their own")] IReadOnlyList<string>? choices = null,
        CancellationToken cancellationToken = default) =>
        // The asking turn, from the context the agent stamps on this hop.
        RunAsync(questionId, conversationId, question, choices ?? [], context.Turn, services, cancellationToken);

    public static async Task<string> RunAsync(
        string questionId,
        string conversationId,
        string question,
        IReadOnlyList<string> choices,
        ConversationContext? turn,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var p = new AskQuestionParams
        {
            QuestionId = questionId,
            ConversationId = conversationId,
            Question = question,
            Choices = choices
        };
        var (chatId, _) = TelegramConversation.Resolve(p.ConversationId);

        // A chat no bot has heard from since this server started can be shown nothing: nobody answered.
        var answer = services.GetRequiredService<BotRegistry>().GetBotForChat(chatId) is { } botClient
            ? await services.GetRequiredService<QuestionRouter>().AskAsync(
                p,
                await Answerers.OfTurnAsync(turn, chatId, services.GetRequiredService<TelegramAccess>()),
                botClient,
                cancellationToken)
            : new QuestionAnswer();

        return JsonSerializer.Serialize(answer, ChannelProtocol.SerializerOptions);
    }
}