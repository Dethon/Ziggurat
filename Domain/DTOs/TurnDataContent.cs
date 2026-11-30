using Microsoft.Extensions.AI;

namespace Domain.DTOs;

// Something a turn says beside its answer for the server that sent it, as JSON the agent's dispatch never reads:
// sent to the channel as ReplyContentType.Data. Made by the conversation group past the agent's run, so no history
// keeps one.
public sealed class TurnDataContent(string json) : AIContent
{
    public string Json { get; } = json;
}