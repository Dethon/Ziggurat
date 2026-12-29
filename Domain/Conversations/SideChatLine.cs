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
}