using Domain.Agents;
using Domain.Contracts;

namespace Infrastructure.Agents.ChatClients;

// What a chat client needs to read its conversation through a summary (CompactedConversation): where
// summaries rest, and which conversation's history its requests are. Handed only to the client of a
// conversation's own agent, with the key its history is stored under: a worker's requests carry its
// parent's conversation and are no part of that history, so its client is given none.
// AtTokens is the size past which a turn at work on a model writes one unasked, at any effort; null and
// only the person's own ask (/compact) writes one.
public sealed record ConversationSummaries(IConversationCompactions Kept, AgentKey Conversation, Func<string, int?> AtTokens);