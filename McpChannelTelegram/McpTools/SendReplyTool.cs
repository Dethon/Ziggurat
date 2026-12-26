using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Tools.Ask;
using McpChannelTelegram.Services;
using ModelContextProtocol.Server;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;

namespace McpChannelTelegram.McpTools;

[McpServerToolType]
public sealed class SendReplyTool
{
    [McpServerTool(Name = ChannelProtocol.SendReplyTool)]
    [Description("Send a response chunk to a Telegram conversation")]
    public static async Task<string> McpRun(
        [Description("Conversation ID in format chatId:threadId")] string conversationId,
        [Description("Response content")] string content,
        [Description("Kind of chunk being sent")] ReplyContentType contentType,
        [Description("Whether this is the final chunk")] bool isComplete,
        [Description("Message ID for grouping related chunks")] string? messageId,
        IServiceProvider services,
        [Description("Key of the turn this reply answers")] string? turnKey = null,
        [Description("Whether the turn this reply answers was agent-initiated")] bool? agentInitiated = null)
    {
        // Telegram accepts the turn key and the agent-initiated flag and reads neither: one
        // conversation is one chat thread, and a late chunk arriving in it is a message like any
        // other. They are on the record so a channel that does care can start reading them.
        var p = new SendReplyParams
        {
            ConversationId = conversationId,
            Content = content,
            ContentType = contentType,
            IsComplete = isComplete,
            MessageId = messageId,
            TurnKey = turnKey,
            AgentInitiated = agentInitiated
        };

        var registry = services.GetRequiredService<BotRegistry>();
        var accumulator = services.GetRequiredService<MessageAccumulator>();
        var (chatId, threadId) = TelegramConversation.Resolve(p.ConversationId);
        var botClient = registry.GetBotForChat(chatId)
                        ?? throw new InvalidOperationException($"No bot registered for chat {chatId}");

        switch (p.ContentType)
        {
            case ReplyContentType.Reasoning:
                // Telegram doesn't show reasoning — ignore
                return "ok";

            case ReplyContentType.Error:
                await SendAccumulatedAsync(botClient, accumulator, p.ConversationId, chatId, threadId, $"⚠️ {p.Content}");
                return "ok";

            case ReplyContentType.StreamComplete:
                await SendAccumulatedAsync(botClient, accumulator, p.ConversationId, chatId, threadId);
                return "ok";

            // A call ends what the reply said before it, which is sent now as a message of its own
            // rather than glued to the front of the answer when the turn ends (user's decision,
            // 2026-12-11). The call itself is not shown, nor any answer to it.
            case ReplyContentType.ToolCall:
                // The question's own message, with its buttons, is about to say it (AskedQuestion).
                if (QuestionAsked(p.Content) is { } question && accumulator.HoldsOnly(p.ConversationId, question))
                {
                    accumulator.Flush(p.ConversationId);
                    return "ok";
                }

                await SendAccumulatedAsync(botClient, accumulator, p.ConversationId, chatId, threadId);
                return "ok";

            case ReplyContentType.ToolResult:
                return "ok";

            default:
                accumulator.Append(p.ConversationId, p.Content);

                if (p.IsComplete)
                {
                    await SendAccumulatedAsync(botClient, accumulator, p.ConversationId, chatId, threadId);
                }

                return "ok";
        }
    }

    private static string? QuestionAsked(string? toolCall)
    {
        try
        {
            return toolCall is { Length: > 0 }
                   && JsonSerializer.Deserialize<ToolCallStep>(toolCall, ChannelProtocol.SerializerOptions) is { } call
                ? AskedQuestion.Of(call)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Telegram refused it, most often for its Markdown, or was never reached. After any other failure the message may
    // be in the chat already, where a second would be a repeat, or would only be refused again.
    private static bool NeverSent(RequestException ex) => ex is
        ApiRequestException { ErrorCode: 400 } or
        {
            InnerException: HttpRequestException
            {
                HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                    or HttpRequestError.SecureConnectionError
            }
        };

    // Each part has its own try, `thenAsIs` last and with no Markdown: whatever becomes of one, the ones after it are
    // still the person's to read. The first failure is thrown at the end, so the reply is not counted delivered.
    private static async Task SendAccumulatedAsync(
        ITelegramBotClient botClient,
        MessageAccumulator accumulator,
        string conversationId,
        long chatId,
        int? threadId,
        string? thenAsIs = null)
    {
        var parts = accumulator.Flush(conversationId).Select(text => (Text: text, Mode: ParseMode.Markdown));
        ExceptionDispatchInfo? failed = null;
        foreach (var (text, mode) in thenAsIs is null ? parts : parts.Append((thenAsIs, ParseMode.None)))
        {
            try
            {
                await SendAsync(text, mode);
            }
            catch (RequestException ex)
            {
                failed ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        failed?.Throw();

        async Task SendAsync(string text, ParseMode mode)
        {
            try
            {
                await botClient.SendMessage(
                    chatId, text, mode, messageThreadId: threadId, cancellationToken: CancellationToken.None);
            }
            catch (RequestException ex) when (mode is not ParseMode.None && NeverSent(ex))
            {
                await botClient.SendMessage(
                    chatId, text, messageThreadId: threadId, cancellationToken: CancellationToken.None);
            }
        }
    }
}