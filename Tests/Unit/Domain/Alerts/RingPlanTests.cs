using Domain.Alerts;
using Domain.DTOs.Voice;
using Shouldly;

namespace Tests.Unit.Domain.Alerts;

public class RingPlanTests
{
    [Fact]
    public void NothingWritten_RingsUntilItIsStopped_ForHalfAnHourAtMost()
    {
        var plan = RingPlan.Of(new InsistentOptions());

        plan.Gap.ShouldBe(TimeSpan.FromSeconds(15));
        plan.Length.ShouldBe(TimeSpan.FromMinutes(30));
        RingPlan.Of(null).ShouldBe(plan);
    }

    [Fact]
    public void ATimer_RingsForTwoMinutes() =>
        RingPlan.Of(Alert.TimerRing).Length.ShouldBe(TimeSpan.FromMinutes(2));

    [Theory]
    [InlineData(10, 3, null, 10, 3)]
    [InlineData(null, 5, null, 15, 5)]
    [InlineData(60, null, null, 60, 30)]
    [InlineData(null, 500, null, 15, 500)]
    // A duration alone is no count either: it rings for as long as was asked.
    [InlineData(null, null, 120, 15, 8)]
    [InlineData(null, null, 3600, 15, 240)]
    [InlineData(50, null, 120, 50, 3)]
    // Of both, whichever is over first.
    [InlineData(10, 3, 600, 10, 3)]
    [InlineData(10, 100, 60, 10, 6)]
    public void WhatWasWritten_Stands(int? gap, int? repeats, int? duration, int gapSeconds, int rounds)
    {
        var plan = RingPlan.Of(new InsistentOptions
        {
            GapSeconds = gap,
            MaxRepeats = repeats,
            MaxDurationSeconds = duration
        });

        plan.Gap.ShouldBe(TimeSpan.FromSeconds(gapSeconds));
        plan.Rounds.ShouldBe(rounds);
    }

    // An alarm of no rounds would be over before anybody heard it.
    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void BelowOne_IsAsIfItHadNotBeenWritten(int written) =>
        RingPlan.Of(new InsistentOptions { GapSeconds = written, MaxRepeats = written, MaxDurationSeconds = written })
            .ShouldBe(RingPlan.Of(new InsistentOptions()));

    // Numbers no clock can count to would stop the alarm from ringing at all.
    [Fact]
    public void NoAlertRingsForMoreThanADay() =>
        RingPlan.Of(new InsistentOptions
        {
            GapSeconds = int.MaxValue,
            MaxRepeats = int.MaxValue,
            MaxDurationSeconds = int.MaxValue
        }).Length.ShouldBe(TimeSpan.FromDays(1));

    // Its last round's gap would run past the end: it is over by then, whatever is left of the gap.
    [Theory]
    [InlineData(1200, null, 1800)]
    [InlineData(50, 120, 120)]
    public void AGapThatDoesNotDivideTheTimeItRings_DoesNotMakeItRingLonger(int gap, int? duration, int seconds) =>
        RingPlan.Of(new InsistentOptions { GapSeconds = gap, MaxDurationSeconds = duration }).Length
            .ShouldBe(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void Gain_RisesFromHalfToFullOverTheFirstFourRounds()
    {
        var plan = RingPlan.Of(new InsistentOptions());

        plan.GainFor(0).ShouldBe(0.5, 0.001);
        plan.GainFor(1).ShouldBe(0.5 + 0.5 / 3, 0.001);
        plan.GainFor(3).ShouldBe(1.0, 0.001);
        plan.GainFor(10).ShouldBe(1.0, 0.001);
    }

    [Fact]
    public void Gain_StartsWhereItWasWritten()
    {
        RingPlan.Of(new InsistentOptions { RampStartPercent = 100 }).GainFor(0).ShouldBe(1.0, 0.001);
        RingPlan.Of(new InsistentOptions { RampStartPercent = 20 }).GainFor(0).ShouldBe(0.2, 0.001);
    }
}