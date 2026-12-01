namespace Domain.DTOs.Metrics.Enums;

// Persisted as integers in metric events (Redis): pin values explicitly, never renumber or reuse.
// See VoiceMetric for the rationale; guarded by BackgroundRunEnumsTests. A member ending in Ms is a duration.
public enum BackgroundRunMetric
{
    Count = 0,
    RunTimeMs = 1,
    DelayMs = 2,

    // All of the runner's time its runs had: a sum, whatever aggregate the others are read by.
    RunnerTimeMs = 3,

    // How many ran out of the time they had.
    OutOfTime = 4
}