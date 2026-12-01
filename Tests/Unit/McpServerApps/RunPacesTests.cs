using Domain.DTOs.Channel;
using McpServerApps.Background;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// How much less often a script that keeps running out of time is run, and what gives it its own interval back.
public class RunPacesTests
{
    private static readonly RunSubject _hers = new("home", "app-1", new Account("home", "her"));
    private static readonly TimeSpan _every = TimeSpan.FromMinutes(5);
    private static readonly ScriptEnd _outOfTime = new(ScriptEnd.Deadline, null);
    private static readonly ScriptEnd _done = new(ScriptEnd.Done, null);

    private readonly RunPaces _paces = new();

    // One may be a moment's: it costs nothing. Each in a row after it doubles the wait.
    [Fact]
    public void EachTimeItRunsOutOfTimeInARow_AfterTheFirst_DoublesTheWait()
    {
        var waits = Enumerable.Range(0, 5).Select(_ => After(_outOfTime).TotalMinutes).ToList();

        waits.ShouldBe([5, 10, 20, 40, 80]);
    }

    [Theory]
    [InlineData(5, 1440)]
    [InlineData(700, 1400)]
    [InlineData(1440, 1440)]
    public void TheWait_IsADayAtMost_AndNeverLessThanItsOwn(int everyMinutes, int mostMinutes)
    {
        var every = TimeSpan.FromMinutes(everyMinutes);
        var waits = Enumerable.Range(0, everyMinutes == 700 ? 2 : 200).Select(_ => After(_outOfTime, every)).ToList();

        waits.ShouldAllBe(wait => wait >= every && wait <= TimeSpan.FromDays(1));
        waits[^1].ShouldBe(TimeSpan.FromMinutes(mostMinutes));
    }

    [Fact]
    public void EndingAsItShould_GivesItsOwnIntervalBack_AndStartsTheCountAgain()
    {
        Repeat(3, () => After(_outOfTime));

        After(_done).ShouldBe(_every);
        After(_outOfTime).ShouldBe(_every);
    }

    // Another version may be the one that is fast enough, and is found out at its own interval.
    [Fact]
    public void AnotherCommit_StartsAfresh_AndUntilItRunsTheSlowOneIsStillSlow()
    {
        Repeat(3, () => After(_outOfTime));

        _paces.WaitOf(_hers, "fixed", _every).ShouldBe(_every);
        _paces.WaitOf(_hers, "slow", _every).ShouldBe(_every * 4);
        _paces.Ended(_hers, "fixed", _outOfTime);
        _paces.WaitOf(_hers, "fixed", _every).ShouldBe(_every);
    }

    // What it asked was not answering: an outage slows nobody, nor does it clear a script that is slow itself.
    [Fact]
    public void RunningOutOfTimeWithACallUnanswered_CountsForNothing()
    {
        Repeat(20, () => After(_outOfTime with { Stalled = true }));
        After(_outOfTime).ShouldBe(_every);

        After(_outOfTime).ShouldBe(_every * 2);
        After(_outOfTime with { Stalled = true }).ShouldBe(_every * 2);
    }

    // Short as it is, a failure is no sign that a script is any faster.
    [Theory]
    [InlineData("threw")]
    [InlineData("memory")]
    [InlineData("died")]
    [InlineData("lost")]
    public void AnyOtherEnd_ChangesNothing(string outcome)
    {
        After(new ScriptEnd(outcome, null)).ShouldBe(_every);
        Repeat(2, () => After(_outOfTime));

        After(new ScriptEnd(outcome, null)).ShouldBe(_every * 2);
    }

    [Fact]
    public void SomebodyElses_AndAnotherApps_AreTheirOwn()
    {
        Repeat(3, () => After(_outOfTime));

        _paces.WaitOf(_hers with { Person = new Account("home", "him") }, "slow", _every).ShouldBe(_every);
        _paces.WaitOf(_hers with { App = "app-2" }, "slow", _every).ShouldBe(_every);
    }

    [Fact]
    public void OneForgotten_StartsAfresh()
    {
        Repeat(3, () => After(_outOfTime));

        _paces.Forget(subject => subject == _hers);

        _paces.WaitOf(_hers, "slow", _every).ShouldBe(_every);
    }

    private TimeSpan After(ScriptEnd end, TimeSpan? every = null)
    {
        _paces.Ended(_hers, "slow", end);
        return _paces.WaitOf(_hers, "slow", every ?? _every);
    }

    private static void Repeat(int times, Action act) => Enumerable.Range(0, times).ToList().ForEach(_ => act());
}