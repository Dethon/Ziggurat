using System.ComponentModel;
using System.Net.Sockets;
using Domain.DTOs;
using Domain.DTOs.Channel;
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
    [Description("Request tool approval from user or notify about auto-approved tools")]
    public static Task<string> McpRun(
        [Description("Conversation ID in format chatId:threadId")] string conversationId,
        [Description("Whether to ask the user (request) or just notify them (notify)")] ApprovalMode mode,
        [Description("Tool requests to approve")] IReadOnlyList<ToolApprovalRequest> requests,
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        [Description("The question's own id, by which it is settled")] string? approvalId = null,
        CancellationToken cancellationToken = default) =>
        // The asking turn, from the context the agent stamps on this hop.
        RunAsync(conversationId, mode, requests, context.Turn, services,
            approvalId, cancellationToken);

    public static async Task<string> RunAsync(
        string conversationId,
        ApprovalMode mode,
        IReadOnlyList<ToolApprovalRequest> requests,
        ConversationContext? turn,
        IServiceProvider services,
        string? approvalId = null,
        CancellationToken cancellationToken = default)
    {
        var p = new RequestApprovalParams
        {
            ConversationId = conversationId,
            Mode = mode,
            Requests = requests,
            ApprovalId = approvalId
        };

        var registry = services.GetRequiredService<BotRegistry>();
        var router = services.GetRequiredService<ApprovalCallbackRouter>();
        var (chatId, threadId) = TelegramConversation.Resolve(p.ConversationId);

        // A tool that ran unasked needs nothing from the person, and a chat is no place for a line per
        // call (user's decision, 2026-11-06): the notification is acknowledged and shown nowhere.
        if (p.Mode == ApprovalMode.Notify)
        {
            return "notified";
        }

        var botClient = registry.GetBotForChat(chatId)
                        ?? throw new InvalidOperationException($"No bot registered for chat {chatId}");

        var access = services.GetRequiredService<TelegramAccess>();
        var answerers = await Answerers.OfTurnAsync(turn, chatId, access);
        var (id, resultTask) = router.RegisterApproval(_approvalTimeout, answerers, cancellationToken, p.ApprovalId);

        var sent = await botClient.SendMessage(
            chatId,
            ApprovalCallbackRouter.FormatApprovalMessage(p.Requests, group: chatId < 0),
            ParseMode.Html,
            replyMarkup: ApprovalCallbackRouter.CreateApprovalKeyboard(id),
            messageThreadId: threadId,
            cancellationToken: CancellationToken.None);
        router.Shown(id, botClient, chatId, sent.MessageId);

        // Asked in a group, the question is also put in its asker's private chat with the bot, where
        // a phone shows it to them alone; the same keyboard answers it from either.
        if (chatId < 0 && Principal.Of(turn)?.Account is { } asker)
        {
            try
            {
                await router.ShowInPrivateChatAsync(id, asker, p.Requests, botClient, access, CancellationToken.None);
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or ApiRequestException)
            {
                // The group already shows it; a private chat the person never opened with this bot, or
                // an accounts service that could not say which it is, costs only the second copy.
            }
        }

        return await resultTask;
    }
}