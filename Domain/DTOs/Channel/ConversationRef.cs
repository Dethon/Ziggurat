using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// One conversation, named from outside it: an agent's, by its id. What a schedule or a watch keeps of
// the conversation that wrote it, and what its fire carries back.
[PublicAPI]
public sealed record ConversationRef(string AgentId, string ConversationId);