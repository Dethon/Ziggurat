using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Domain.Alerts;

// What is to be rung, for whom and where: a household's timer or glucose alarm.
public sealed record Alert
{
    // How a timer rings, and an alarm that says nothing of how: heard at once at full volume, ten seconds
    // apart for two minutes, which is also how long a channel rings (AlertRelay.RingWindow).
    public static readonly InsistentOptions TimerRing = new() { GapSeconds = 10, MaxRepeats = 12, RampStartPercent = 100 };

    public required string TenantId { get; init; }

    // The satellites it rings on, or null for its people's channels alone.
    public AnnounceTarget? Target { get; init; }

    // Whose channels it rings on when it cannot be heard, or understood, at a satellite.
    public required IReadOnlyList<Account> People { get; init; }

    public required string Text { get; init; }
    public required AnnounceKind Kind { get; init; }
    public required InsistentOptions Insistent { get; init; }

    // The agent of the turn that set it, which on Telegram says which bot speaks to the person.
    public string? AgentId { get; init; }
}

// Where an alert came to ring. Both is a satellite sounding its tone with no words, and the channels
// saying what it is about.
[Flags]
public enum AlertRang
{
    Nowhere = 0,
    Satellites = 1,
    Channels = 2,
    Both = Satellites | Channels
}