using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What a side chat's line begins with: the main chat's whole, so the model answers knowing all of it and the provider
// finds its cached prompt again. Each message is marked as inherited, which is what keeps it from being shown, counted,
// searched or rewritten in the side chat, and keeps its name, by which the summary it is read through is found.
public static class SideChatLine
{
    public static IReadOnlyList<ChatMessage> Of(IReadOnlyList<ChatMessage> main) =>
        [.. FailedTurns.LeftOut(main).Select(m =>
        {
            var copy = m.Copied();
            copy.MarkInherited();
            return copy;
        })];

    // How far into the main chat a side chat's line has read: the last message it began with, or that one of its own
    // was told through. answeredAgain: a message on the line that a reroll answers, whose own note is written anew.
    public static string? ReadThrough(IReadOnlyList<ChatMessage> side, string? answeredAgain = null)
    {
        var line = FailedTurns.LeftOut(side);
        var told = line.TakeWhile(m => answeredAgain is null || m.GetEntryId() != answeredAgain)
            .Where(m => !m.IsInherited())
            .Select(m => m.GetSideChat()?.Through)
            .LastOrDefault(through => through is not null);
        var began = line.TakeWhile(m => m.IsInherited()).Count();
        return told ?? (began == 0 ? null : HistoryEntries.IdAt(line, began - 1));
    }
}