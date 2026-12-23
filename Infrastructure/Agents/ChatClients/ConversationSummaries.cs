using Domain.Contracts;

namespace Infrastructure.Agents.ChatClients;

// What a chat client needs to read its history through a summary (CompactedConversation): where
// summaries rest, and the key the history its requests are is stored under (AgentSpec.OwnHistory). A
// client whose requests are kept nowhere is given none.
// AtTokens is the size past which a turn at work on a model writes one unasked, at any effort; null and
// only the person's own ask (/compact) writes one.
public sealed record ConversationSummaries(IConversationCompactions Kept, string History, Func<string, int?> AtTokens)
{
    public static readonly TimeSpan DefaultAnswerWithin = TimeSpan.FromMinutes(15);

    // How long the host may say nothing of a summary, before its first word and between any two after it:
    // far longer than of a turn's answer. A model thinks a whole long conversation over in silence, and
    // Astra on a plan said that it had begun and nothing more for a turn's hundred seconds, seven
    // summaries running and four tries at each (2026-12-23).
    public TimeSpan AnswerWithin { get; init; } = DefaultAnswerWithin;
}