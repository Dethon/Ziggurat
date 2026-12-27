using Domain.DTOs.Voice;

namespace Domain.Alerts;

// How an alert rings: a round every Gap until somebody stops it or its rounds are over. The satellites that sound
// it and the channels that show it both read it here, so neither falls silent before the other.
public sealed record RingPlan(TimeSpan Gap, int Rounds, TimeSpan Length, double RampStart)
{
    // What was left out, or was below one: an alarm of no rounds would be over with nobody having heard it.
    private const int DefaultGapSeconds = 15;
    private const int DefaultRampStartPercent = 50;
    private const int RampRounds = 4;
    private static readonly TimeSpan _untilStopped = TimeSpan.FromMinutes(30);

    // The longest of any: past it lie numbers a timer cannot wait for, and an alert that throws rings nowhere.
    private static readonly TimeSpan _longest = TimeSpan.FromDays(1);

    public static RingPlan Of(InsistentOptions? options)
    {
        var count = Written(options?.MaxRepeats);
        var duration = Seconds(options?.MaxDurationSeconds);
        var gap = Seconds(options?.GapSeconds) ?? TimeSpan.FromSeconds(DefaultGapSeconds);
        var within = duration ?? (count is null ? _untilStopped : _longest);
        var rounds = (int)Math.Min(count ?? int.MaxValue, Math.Ceiling(within / gap));

        return new RingPlan(
            gap,
            rounds,
            TimeSpan.FromTicks(Math.Min((gap * rounds).Ticks, within.Ticks)),
            Math.Clamp(options?.RampStartPercent ?? DefaultRampStartPercent, 1, 100) / 100.0);
    }

    // Playback gain for a 0-based round: linear from RampStart to 1.0 across the first rounds, full volume after.
    public double GainFor(int round) => Math.Min(1.0, RampStart + (1.0 - RampStart) * round / (RampRounds - 1));

    private static int? Written(int? value) => value is >= 1 ? value : null;

    private static TimeSpan? Seconds(int? value) =>
        Written(value) is { } seconds ? TimeSpan.FromSeconds(Math.Min(seconds, _longest.TotalSeconds)) : null;
}