using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;

namespace Dashboard.Client.State.Background;

public record BackgroundState
{
    public IReadOnlyList<BackgroundRunEvent> Events { get; init; } = [];
    public IReadOnlyList<LatencyTrendSeries> Trend { get; init; } = [];
    // Each with the choice it was read by, which the one now picked is not until the next has been read.
    public BackgroundRunsSummary Summary { get; init; } = new(0, 0, 0, 0);
    public int SummaryDays { get; init; } = 1;
    public BackgroundRunDimension GroupBy { get; init; } = BackgroundRunDimension.App;
    public BackgroundRunMetric Metric { get; init; } = BackgroundRunMetric.RunnerTimeMs;
    public Dictionary<string, decimal> Breakdown { get; init; } = [];
    public BackgroundRunDimension BreakdownBy { get; init; } = BackgroundRunDimension.App;
    // The last how many days the page reads: a rolling window the server resolves on every read.
    public int Days { get; init; } = 1;
    public Aggregation Agg { get; init; } = Aggregation.P95;
}