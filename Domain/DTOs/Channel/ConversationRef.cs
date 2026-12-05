using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// One conversation, named from outside it: an agent's, by its id. What a delegation says of where
// the turn that wrote its schedule or watch was working.
[PublicAPI]
public sealed record ConversationRef(
    [property: JsonPropertyName("agt")] string AgentId,
    [property: JsonPropertyName("cnv")] string ConversationId);