using WebChat.Client.Models;

namespace WebChat.Client.Helpers;

// Words carried between a main chat and its side chat, always into a composer: the person sends them.
public static class SideChatWords
{
    // Markdown's own quote, with the caret left on a line of its own under it.
    public static string Quoted(string words) =>
        string.Concat(words.Trim().ReplaceLineEndings("\n").Split('\n')
            .Select(line => string.IsNullOrWhiteSpace(line) ? ">\n" : $"> {line}\n")) + "\n";

    // The main chat's agent has not seen the side chat, so it is told where these come from.
    public static string ForMainChat(string words) => $"From a side chat:\n\n{Quoted(words)}";

    public static string? LastAnswer(IReadOnlyList<ChatMessageModel> rows) =>
        rows.LastOrDefault(row => row is { Role: "assistant", IsError: false, NoReply: false }
                                  && !string.IsNullOrWhiteSpace(row.Content))?.Content;
}