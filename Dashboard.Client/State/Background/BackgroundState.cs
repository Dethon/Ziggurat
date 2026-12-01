using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;

namespace Dashboard.Client.State.Background;

public record BackgroundState
{
    public IReadOnlyList<BackgroundRunEvent> Events { get; init; } = [];
    public IReadOnlyList<LatencyTrendSeries> Trend { get; init; } = [];
    public BackgroundRunsSummary Summary { get; init; } = new(0, 0, 0, 0);
    public BackgroundRunDimension GroupBy { get; init; } = BackgroundRunDimension.App;
    public BackgroundRunMetric Metric { get; init; } = BackgroundRunMetric.RunnerTimeMs;
    public Dictionary<string, decimal> Breakdown { get; init; } = [];
    // The last how many days the page reads: a rolling window the server resolves on every read.
    public int Days { get; init; } = 1;
    public Aggregation Agg { get; init; } = Aggregation.P95;
}