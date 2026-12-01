namespace Domain.DTOs.Metrics.Enums;

// Persisted as integers in metric events (Redis): pin values explicitly, never renumber or reuse.
// See VoiceMetric for the rationale; guarded by BackgroundRunEnumsTests.
public enum BackgroundRunDimension
{
    App = 0,
    Outcome = 1,
    Household = 2
}