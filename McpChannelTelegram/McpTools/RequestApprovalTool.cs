using System.ComponentModel;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Mcp.Hosting;
using McpChannelTelegram.Services;
using McpChannelTelegram.Settings;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;

namespace McpChannelTelegram.McpTools;

[McpServerToolType]
public sealed class RequestApprovalTool
{
    private static readonly TimeSpan _approvalTimeout = TimeSpan.FromMinutes(2);

    [McpServerTool(Name = ChannelProtocol.RequestApprovalTool)]
    [Description("Request tool approval from user")]
    public static Task<string> McpRun(
        [Description("Conversation ID in format chatId:threadId")] string conversationId,
        [Description("Tool requests to approve")] IReadOnlyList<ToolApprovalRequest> requests,
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        [Description("The question's own id, by which it is settled")] string? approvalId = null,
        CancellationToken cancellationToken = default) =>
        // The asking turn, from the context the agent stamps on this hop.
        RunAsync(conversationId, requests, context.Turn, services,
            approvalId, cancellationToken);

    public static async Task<string> RunAsync(
        string conversationId,
        IReadOnlyList<ToolApprovalRequest> requests,
        ConversationContext? turn,
        IServiceProvider services,
        string? approvalId = null,
        CancellationToken cancellationToken = default)
    {
        var p = new RequestApprovalParams
        {
            ConversationId = conversationId,
            Requests = requests,
            ApprovalId = approvalId
        };

        var registry = services.GetRequiredService<BotRegistry>();
        var router = services.GetRequiredService<ApprovalCallbackRouter>();
        var (chatId, threadId) = TelegramConversation.Resolve(p.ConversationId);

        var botClient = registry.GetBotForChat(chatId)
                        ?? throw new InvalidOperationException($"No bot registered for chat {chatId}");

        var asker = Principal.Of(turn)?.Account;
        var access = services.GetRequiredService<TelegramAccess>();
        var answerers = await Answerers.OfTurnAsync(turn, chatId, access);
        var (id, resultTask) = router.RegisterApproval(_approvalTimeout, answerers, cancellationToken, p.ApprovalId);

        var sent = await botClient.SendMessage(
            chatId,
            ApprovalCallbackRouter.FormatApprovalMessage(p.Requests, group: chatId < 0),
            ParseMode.Html,
            replyMarkup: ApprovalCallbackRouter.CreateApprovalKeyboard(id, asker, p.Requests, askedHere: true),
            messageThreadId: threadId,
            cancellationToken: CancellationToken.None);
        router.Shown(id, botClient, chatId, sent.MessageId);

        // Asked in a group, the question is also put in its asker's private chat with the bot, where
        // a phone shows it to them alone; the same keyboard answers it from either.
        if (chatId < 0 && asker is not null)
        {
            try
            {
                await router.ShowInPrivateChatAsync(id, asker, p.Requests, botClient, access, CancellationToken.None);
            }
            catch (Exception ex) when (ex is AccountsUnavailableException or ApiRequestException)
            {
                // The group already shows it; a private chat the person never opened with this bot, or
                // an accounts service that could not say which it is, costs only the second copy.
            }
        }

        return await resultTask;
    }
}