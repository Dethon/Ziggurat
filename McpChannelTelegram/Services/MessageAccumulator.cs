using System.Collections.Concurrent;
using System.Text;
using Domain.Tools.Ask;

namespace McpChannelTelegram.Services;

public sealed class MessageAccumulator
{
    private const int TelegramMessageLimit = 4096;

    private readonly ConcurrentDictionary<string, StringBuilder> _buffers = new();

    public void Append(string conversationId, string text)
    {
        _buffers.AddOrUpdate(
            conversationId,
            _ => new StringBuilder(text),
            (_, sb) => sb.Append(text));
    }

    // Whether all that waits to be said is the question about to be asked (AskedQuestion).
    public bool HoldsOnly(string conversationId, string question) =>
        _buffers.TryGetValue(conversationId, out var sb) && AskedQuestion.IsOnlyRepeatedBy(question, sb.ToString());

    public IReadOnlyList<string> Flush(string conversationId)
    {
        if (!_buffers.TryRemove(conversationId, out var sb) || sb.Length == 0)
        {
            return [];
        }

        var fullText = sb.ToString();

        return fullText.Length <= TelegramMessageLimit
            ? [fullText]
            : SplitMessage(fullText);
    }

    private static List<string> SplitMessage(string text)
    {
        var chunks = new List<string>();
        var remaining = text.AsSpan();

        while (remaining.Length > 0)
        {
            if (remaining.Length <= TelegramMessageLimit)
            {
                chunks.Add(remaining.ToString());
                break;
            }

            var slice = remaining[..TelegramMessageLimit];
            var splitIndex = slice.LastIndexOf('\n');

            if (splitIndex <= 0)
            {
                splitIndex = TelegramMessageLimit;
            }

            chunks.Add(remaining[..splitIndex].ToString());
            remaining = remaining[splitIndex..].TrimStart('\n');
        }

        return chunks;
    }
}