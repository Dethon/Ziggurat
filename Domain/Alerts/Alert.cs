using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Domain.Alerts;

// What is to be rung, for whom and where: a household's timer or glucose alarm.
public sealed record Alert
{
    // How long an alarm goes unanswered where it rings before its people are looked for elsewhere.
    public static readonly TimeSpan UnansweredAfter = TimeSpan.FromMinutes(3);

    // How a timer rings: heard at once at full volume, ten seconds apart for two minutes.
    public static readonly InsistentOptions TimerRing = new() { GapSeconds = 10, MaxRepeats = 12, RampStartPercent = 100 };

    public required string TenantId { get; init; }

    // The satellites it rings on, or null for its people's channels alone.
    public AnnounceTarget? Target { get; init; }

    // Whose channels it rings on when it cannot be heard, or understood, at a satellite, or is stopped at none.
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