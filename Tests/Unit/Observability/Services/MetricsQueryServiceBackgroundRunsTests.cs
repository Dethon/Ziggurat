using System.Text.Json;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Metrics;
using Moq;
using Observability;
using Observability.Services;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Unit.Observability.Services;

// The background family as the dashboard reads it: what of the runner's time each app had, how its runs
// ended, and how long runs take and how late they begin over time.
public class MetricsQueryServiceBackgroundRunsTests
{
    private const string Watch = "watch-a1";
    private const string Slow = "slow-b2";

    private readonly Mock<IDatabase> _db = new();
    private readonly MetricsQueryService _sut;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateOnly _date = new(2026, 12, 1);
    private static readonly MetricDateRange _range = MetricDateRange.Spanning(_date, _date);

    public MetricsQueryServiceBackgroundRunsTests()
    {
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(_db.Object);
        _db.Setup(d => d.SetMembersAsync(MetricKeys.Scopes, It.IsAny<CommandFlags>())).ReturnsAsync(["t-1", "t-2"]);
        _sut = new MetricsQueryService(redis.Object);

        Holds("t-1",
            Run(Watch, BackgroundRunOutcomes.Done, took: 100, late: 1000, hour: 10),
            Run(Watch, BackgroundRunOutcomes.Done, took: 300, late: 3000, hour: 10),
            Run(Slow, BackgroundRunOutcomes.Deadline, took: 5000, late: 60_000, hour: 12));
        Holds("t-2", Run("theirs-c3", "threw", took: 700, late: 0, hour: 10));
    }

    [Theory]
    [InlineData(BackgroundRunMetric.Count, 2, 1)]
    [InlineData(BackgroundRunMetric.RunTimeMs, 200, 5000)]
    [InlineData(BackgroundRunMetric.DelayMs, 2000, 60_000)]
    [InlineData(BackgroundRunMetric.RunnerTimeMs, 400, 5000)]
    [InlineData(BackgroundRunMetric.OutOfTime, 0, 1)]
    public async Task Grouped_ByApp(BackgroundRunMetric metric, int watch, int slow) =>
        (await _sut.GetBackgroundRunsGroupedAsync(BackgroundRunDimension.App, metric, _range, household: "t-1"))
            .ShouldBe(new Dictionary<string, decimal> { [Watch] = watch, [Slow] = slow }, ignoreOrder: true);

    [Fact]
    public async Task Grouped_ByHowTheyEnded() =>
        (await _sut.GetBackgroundRunsGroupedAsync(BackgroundRunDimension.Outcome, BackgroundRunMetric.Count, _range, household: "t-1"))
            .ShouldBe(new Dictionary<string, decimal>
            {
                [BackgroundRunOutcomes.Done] = 2,
                [BackgroundRunOutcomes.Deadline] = 1
            }, ignoreOrder: true);

    // Whose runs have the runner's time, with everybody's read.
    [Fact]
    public async Task Grouped_ByHousehold() =>
        (await _sut.GetBackgroundRunsGroupedAsync(BackgroundRunDimension.Household, BackgroundRunMetric.RunnerTimeMs, _range))
            .ShouldBe(new Dictionary<string, decimal> { ["t-1"] = 5400, ["t-2"] = 700 }, ignoreOrder: true);

    [Fact]
    public async Task Summary_IsWhatTheWindowsRunsComeTo_ForTheHouseholdAsked()
    {
        (await _sut.GetBackgroundRunsSummaryAsync(_range, "t-1")).ShouldBe(new BackgroundRunsSummary(3, 1, 5400, 60_000));
        (await _sut.GetBackgroundRunsSummaryAsync(_range, "t-3")).ShouldBe(new BackgroundRunsSummary(0, 0, 0, 0));
    }

    // All the time an app's runs had is a sum, so the aggregate picked for the others leaves it alone.
    [Fact]
    public async Task Grouped_ByTheAggregateAsked_ButForTheRunnersTime()
    {
        async Task<decimal> of(BackgroundRunMetric metric) => (await _sut.GetBackgroundRunsGroupedAsync(
            BackgroundRunDimension.App, metric, _range, Aggregation.Max, "t-1"))[Watch];

        (await of(BackgroundRunMetric.RunTimeMs)).ShouldBe(300);
        (await of(BackgroundRunMetric.DelayMs)).ShouldBe(3000);
        (await of(BackgroundRunMetric.RunnerTimeMs)).ShouldBe(400);
    }

    // No run in an hour is no point: a zero would say one had started on time.
    [Fact]
    public async Task Trend_IsRunTimeAndDelay_WithNoPointWhereNothingRan()
    {
        var trend = await _sut.GetBackgroundRunsTrendAsync(_range, Aggregation.Max, "t-1");

        trend.Select(series => series.Stage).ShouldBe(["Run time", "Delay"]);
        trend[0].Points.Select(point => (point.Bucket.Hour, point.Value)).ShouldBe([(10, 300m), (12, 5000m)]);
        trend[1].Points.Select(point => (point.Bucket.Hour, point.Value)).ShouldBe([(10, 3000m), (12, 60_000m)]);
    }

    [Fact]
    public async Task Trend_WhereNothingRan_IsNone() =>
        (await _sut.GetBackgroundRunsTrendAsync(_range, household: "t-3")).ShouldBeEmpty();

    private static BackgroundRunEvent Run(string app, string outcome, long took, long late, int hour) => new()
    {
        App = app,
        Outcome = outcome,
        DurationMs = took,
        DelayMs = late,
        Timestamp = new DateTimeOffset(_date, new TimeOnly(hour, 0), TimeSpan.Zero)
    };

    private void Holds(string household, params BackgroundRunEvent[] runs) =>
        _db.Setup(d => d.SortedSetRangeByScoreAsync($"metrics:background:{household}:2026-12-01", It.IsAny<double>(), It.IsAny<double>(),
                It.IsAny<Exclude>(), It.IsAny<Order>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync([.. runs.Select(run => new RedisValue(JsonSerializer.Serialize<MetricEvent>(run, _jsonOptions)))]);
}