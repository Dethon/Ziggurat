using System.Globalization;
using Domain.DTOs.WebChat;

namespace WebChat.Client.Components.Chat;

// What the line a conversation was summarised at says (CompactionDivider): how much less is read from
// there on, short enough to sit in the line, and the whole of it for whoever asks.
public static class CompactionDisplay
{
    // None while the summary is still being written: what it reads as is not known yet.
    public static string? Tokens(CompactionMark mark) =>
        mark.TokensAfter is { } after ? $"{Short(mark.TokensBefore)} → {Short(after)} tokens" : null;

    public static string? Told(CompactionMark mark) =>
        mark.TokensAfter is { } after
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"About {mark.TokensBefore:N0} tokens are now read as about {after:N0}. Nothing was deleted: the summary is read in place of what came before.")
            : null;

    private static string Short(int tokens) => tokens switch
    {
        >= 999_500 => (tokens / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (tokens / 1_000d).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => tokens.ToString(CultureInfo.InvariantCulture)
    };
}