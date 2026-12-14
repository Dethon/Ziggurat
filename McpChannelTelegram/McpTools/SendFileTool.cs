using System.ComponentModel;
using Domain.DTOs.Channel;
using McpChannelTelegram.Services;
using ModelContextProtocol.Server;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace McpChannelTelegram.McpTools;

// A file the turn shows its person (file_show), sent into the conversation's chat as the file it is.
// Nothing is kept here (ADR 0022): the bytes arrive with the call and leave with the send.
[McpServerToolType]
public sealed class SendFileTool
{
    // What Telegram shows as a photo; any other picture (an SVG, an animation) it would refuse or flatten.
    private static readonly HashSet<string> _photoTypes =
        new(["image/png", "image/jpeg", "image/webp"], StringComparer.OrdinalIgnoreCase);

    // Telegram takes a photo of at most 10 MB; a larger one goes as the file.
    private const long MaxPhotoBytes = 10L * 1024 * 1024;

    [McpServerTool(Name = ChannelProtocol.SendFileTool)]
    [Description("Send a file into a Telegram conversation")]
    public static async Task<string> McpRun(
        [Description("Conversation ID in format chatId:threadId")] string conversationId,
        [Description("The file's name")] string fileName,
        [Description("The file's media type")] string mediaType,
        [Description("The file's bytes, base64")] string content,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var (chatId, threadId) = TelegramConversation.Resolve(conversationId);
        var bot = services.GetRequiredService<BotRegistry>().GetBotForChat(chatId)
                  ?? throw new InvalidOperationException($"No bot registered for chat {chatId}");
        var bytes = Convert.FromBase64String(content);

        if (_photoTypes.Contains(mediaType) && bytes.LongLength <= MaxPhotoBytes)
        {
            try
            {
                await bot.SendPhoto(chatId, File(bytes, fileName), messageThreadId: threadId, cancellationToken: cancellationToken);
                return "ok";
            }
            catch (ApiRequestException)
            {
                // A picture Telegram will not show as a photo (its proportions, its size once decoded) is
                // still the person's file.
            }
        }

        await bot.SendDocument(chatId, File(bytes, fileName), messageThreadId: threadId, cancellationToken: cancellationToken);
        return "ok";
    }

    private static InputFileStream File(byte[] bytes, string fileName) => InputFile.FromStream(new MemoryStream(bytes), fileName);
}