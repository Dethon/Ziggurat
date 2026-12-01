using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;

namespace Dashboard.Client.State.Background;

public record SetBackgroundEvents(IReadOnlyList<BackgroundRunEvent> Events) : IAction;
public record AppendBackgroundEvent(BackgroundRunEvent Event) : IAction;
public record SetBackgroundTrend(IReadOnlyList<LatencyTrendSeries> Trend) : IAction;
public record SetBackgroundSummary(BackgroundRunsSummary Summary, int Days) : IAction;
public record SetBackgroundBreakdown(Dictionary<string, decimal> Breakdown, BackgroundRunDimension By) : IAction;
public record SetBackgroundGroupBy(BackgroundRunDimension GroupBy) : IAction;
public record SetBackgroundMetric(BackgroundRunMetric Metric) : IAction;
public record SetBackgroundDays(int Days) : IAction;
public record SetBackgroundAgg(Aggregation Agg) : IAction;

public sealed class BackgroundStore : Store<BackgroundState>
{
    public BackgroundStore() : base(new BackgroundState()) { }

    public void SetEvents(IReadOnlyList<BackgroundRunEvent> events) =>
        Dispatch(new SetBackgroundEvents(events), static (s, a) => s with { Events = a.Events });

    public void AppendEvent(BackgroundRunEvent evt) =>
        Dispatch(new AppendBackgroundEvent(evt), static (s, a) => s with { Events = EventWindow.Append(s.Events, a.Event) });

    public void SetTrend(IReadOnlyList<LatencyTrendSeries> trend) =>
        Dispatch(new SetBackgroundTrend(trend), static (s, a) => s with { Trend = a.Trend });

    public void SetSummary(BackgroundRunsSummary summary, int days) =>
        Dispatch(new SetBackgroundSummary(summary, days), static (s, a) => s with { Summary = a.Summary, SummaryDays = a.Days });

    public void SetBreakdown(Dictionary<string, decimal> breakdown, BackgroundRunDimension by) =>
        Dispatch(new SetBackgroundBreakdown(breakdown, by), static (s, a) => s with { Breakdown = a.Breakdown, BreakdownBy = a.By });

    public void SetGroupBy(BackgroundRunDimension groupBy) =>
        Dispatch(new SetBackgroundGroupBy(groupBy), static (s, a) => s with { GroupBy = a.GroupBy });

    public void SetMetric(BackgroundRunMetric metric) =>
        Dispatch(new SetBackgroundMetric(metric), static (s, a) => s with { Metric = a.Metric });

    public void SetDays(int days) =>
        Dispatch(new SetBackgroundDays(days), static (s, a) => s with { Days = a.Days });

    public void SetAgg(Aggregation agg) =>
        Dispatch(new SetBackgroundAgg(agg), static (s, a) => s with { Agg = a.Agg });
}