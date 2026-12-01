using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Metrics;
using Domain.Security.Signing;
using Microsoft.Agents.AI;

namespace Domain.Monitor;

// One message the agent answers, together with where its replies go, the key every reply of
// this turn echoes back, the latency span that ends on its first delivered chunk, and who it acts
// for as its assertion verified when it arrived (none for a fire). Minted once, when the turn
// starts, so an update cannot travel with targets belonging to a different message.
internal sealed record Turn(
    ChannelMessage Message,
    IReadOnlyList<DeliveryTarget> Targets,
    LatencyScope FirstReply,
    string TurnKey,
    // The group's publisher, naming the household its agent was built for: an error the turn's reply
    // carries, or a failure to deliver it, is that household's, as its latency and runs are.
    IMetricsPublisher Metrics,
    IdentityClaims? Identity = null,
    // The household whose own connection the message came on, none for a channel serving every
    // household: whose server still holds the message's files.
    string? ChannelHouseholdId = null)
{
    // The same fact the group already tests when it announces a turn start, read here so a reply
    // and the announce cannot disagree about what started this turn.
    public bool AgentInitiated => Message.Origin is not null;

    // The targets this turn no longer waits for, since their channels paused while others were being
    // sent the same reply, each with the last thing being sent to it (ReplyDispatcher).
    public ConcurrentDictionary<DeliveryTarget, Task> LeftBehind { get; } = new();
}

internal sealed record TurnUpdate(AgentResponseUpdate Update, Turn Turn);