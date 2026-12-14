using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Tools.Ask;
using McpChannelTelegram.Services;
using ModelContextProtocol.Server;
using Telegram.Bot;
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
                await SendAccumulatedAsync(botClient, accumulator, p.ConversationId, chatId, threadId);
                await botClient.SendMessage(
                    chatId,
                    $"⚠️ {p.Content}",
                    messageThreadId: threadId,
                    cancellationToken: CancellationToken.None);
                return "ok";

            case ReplyContentType.StreamComplete:
                await SendAccumulatedAsync(botClient, accumulator, p.ConversationId, chatId, threadId);
                return "ok";

            // A call ends what the reply said before it, which is sent now as a message of its own
            // rather than glued to the front of the answer when the turn ends (user's decision,
            // 2026-12-11). The call itself is not shown, nor any answer to it.
            case ReplyContentType.ToolCall:
                // A model writes its question out and then asks it in the same words: the question's own
                // message, with its buttons, is about to say it, so a line that only repeats it is dropped.
                if (QuestionAsked(p.Content) is { } question && accumulator.Holds(p.ConversationId, question))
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

    // The question a call asks the person, when the call is the model's own question for them.
    private static string? QuestionAsked(string? toolCall)
    {
        try
        {
            return toolCall is { Length: > 0 }
                   && JsonSerializer.Deserialize<ToolCallStep>(toolCall, ChannelProtocol.SerializerOptions)
                       is { Name: { } name, Arguments: { } arguments }
                   && name == AskPersonTool.Callable
                   && JsonNode.Parse(arguments)?["question"] is JsonValue question
                   && question.TryGetValue<string>(out var asked)
                ? asked
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task SendAccumulatedAsync(
        ITelegramBotClient botClient,
        MessageAccumulator accumulator,
        string conversationId,
        long chatId,
        int? threadId)
    {
        var chunks = accumulator.Flush(conversationId);
        foreach (var chunk in chunks)
        {
            try
            {
                await botClient.SendMessage(
                    chatId,
                    chunk,
                    ParseMode.Markdown,
                    messageThreadId: threadId,
                    cancellationToken: CancellationToken.None);
            }
            catch
            {
                // Markdown parse failure — retry as plain text
                await botClient.SendMessage(
                    chatId,
                    chunk,
                    messageThreadId: threadId,
                    cancellationToken: CancellationToken.None);
            }
        }
    }
}