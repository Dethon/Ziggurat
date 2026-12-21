using Domain.Contracts;

namespace Infrastructure.Agents.ChatClients;

// What a chat client needs to read its history through a summary (CompactedConversation): where
// summaries rest, and the key the history its requests are is stored under (AgentSpec.OwnHistory). A
// client whose requests are kept nowhere is given none.
// AtTokens is the size past which a turn at work on a model writes one unasked, at any effort; null and
// only the person's own ask (/compact) writes one.
public sealed record ConversationSummaries(IConversationCompactions Kept, string History, Func<string, int?> AtTokens);