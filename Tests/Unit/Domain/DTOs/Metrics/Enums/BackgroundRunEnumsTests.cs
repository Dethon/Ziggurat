using Domain.DTOs.Metrics.Enums;
using Shouldly;

namespace Tests.Unit.Domain.DTOs.Metrics.Enums;

// Persisted as integers in Redis metric events, so the numbers are the wire format: only ever
// append. The same guard VoiceEnumsTests gives the voice family.
public class BackgroundRunEnumsTests
{
    [Theory]
    [InlineData(BackgroundRunDimension.App, 0)]
    [InlineData(BackgroundRunDimension.Outcome, 1)]
    [InlineData(BackgroundRunDimension.Household, 2)]
    public void BackgroundRunDimension_HasPinnedWireValues(BackgroundRunDimension dimension, int expected) =>
        ((int)dimension).ShouldBe(expected);

    [Theory]
    [InlineData(BackgroundRunMetric.Count, 0)]
    [InlineData(BackgroundRunMetric.RunTimeMs, 1)]
    [InlineData(BackgroundRunMetric.DelayMs, 2)]
    [InlineData(BackgroundRunMetric.RunnerTimeMs, 3)]
    [InlineData(BackgroundRunMetric.OutOfTime, 4)]
    public void BackgroundRunMetric_HasPinnedWireValues(BackgroundRunMetric metric, int expected) =>
        ((int)metric).ShouldBe(expected);
}