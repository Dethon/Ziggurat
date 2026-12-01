using Domain.DTOs.Channel;
using McpServerApps.Background;
using McpServerApps.Store;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// Which waiting run goes next: households share the runner's time, not its turns, so what is slow costs
// mostly its own.
public class WaitingRunsTests
{
    private static readonly DateTimeOffset _start = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
    private static readonly TimeSpan _slow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _quick = TimeSpan.FromSeconds(0.1);

    private readonly WaitingRuns _waiting = new();
    private int _added;

    // Both always have something waiting: each has its half of the time, however many runs that is.
    [Fact]
    public void HouseholdsWithRunsWaiting_HaveTheSameTime_HoweverLongTheirRuns()
    {
        Add("slow", 200);
        Add("quick", 2000);
        var used = new Dictionary<string, TimeSpan> { ["slow"] = default, ["quick"] = default };

        for (var i = 0; i < 1000; i++)
        {
            var household = Take(h => h == "slow" ? _slow : _quick);
            used[household] += household == "slow" ? _slow : _quick;
        }

        (used["slow"] - used["quick"]).Duration().ShouldBeLessThanOrEqualTo(_slow + _quick);
    }

    // It starts level with whoever is waiting: what it did not use while it was idle is not saved up for it,
    // or it would hold the runner until it had.
    [Fact]
    public void AHouseholdThatWasIdle_HasNothingSavedUp()
    {
        Add("busy", 100);
        Repeat(100, () => Take(_ => _slow));
        Add("busy", 20);
        Add("idle", 20);

        var order = Repeat(10, () => Take(_ => _slow));

        order.Count(household => household == "idle").ShouldBe(5);
    }

    // Nor does it wait out what another has waiting.
    [Fact]
    public void AHouseholdsRun_GoesAfterAtMostOneMoreOfAnothers()
    {
        Add("busy", 50);
        Repeat(10, () => Take(_ => _slow));
        var underWay = _waiting.Next.ShouldNotBeNull();

        Add("newcomer", 1);
        _waiting.Ran(underWay, _slow);

        Take(_ => _slow).ShouldBe("newcomer");
    }

    // What it used while others waited stays against it, so being idle for a moment is no way round its share;
    // but it is no more than its last run took.
    [Fact]
    public void AHouseholdThatComesBack_OwesAtMostWhatItsLastRunTook()
    {
        Add("home", 1);
        Add("busy", 200);
        Take(_ => _slow).ShouldBe("home");
        Repeat(30, () => Take(_ => _quick)).ShouldAllBe(household => household == "busy");

        Add("home", 1);

        // Five seconds, of which those thirty have had three.
        Repeat(40, () => Take(_ => _quick)).IndexOf("home").ShouldBe(20);
    }

    // What came due while a run was under way waited for it, though nothing else did when it began.
    [Fact]
    public void WhatCameDueDuringARun_WaitedForIt()
    {
        Add("slow", 1);
        Take(_ => _slow);
        Add("slow", 1);
        Add("quick", 20);
        _waiting.Looked();

        Repeat(20, () => Take(_ => _quick)).ShouldAllBe(household => household == "quick");
    }

    // With nobody waiting a run costs nobody anything, so it is not held against its household once somebody is.
    [Fact]
    public void WhatWasUsedWithNobodyWaiting_IsNotHeldAgainstItsHousehold()
    {
        Add("slow", 1);
        Take(_ => TimeSpan.FromMinutes(1));
        _waiting.Looked();
        Add("slow", 1);
        Add("quick", 20);

        Repeat(2, () => Take(_ => _quick)).ShouldContain("slow");
    }

    // Between households that used the same, such as with runs that take no time to speak of, it is turns.
    [Fact]
    public void WithNothingBetweenThem_HouseholdsTakeTurns()
    {
        Add("first", 3);
        Add("second", 3);

        Repeat(6, () => Take(_ => TimeSpan.Zero)).ShouldBe(["first", "second", "first", "second", "first", "second"]);
    }

    [Fact]
    public void OfOneHouseholds_TheOneWaitingLongestGoesFirst_AndEachWaitsOnce()
    {
        var later = Run("home", due: _start.AddMinutes(1));
        var sooner = Run("home", due: _start);
        _waiting.Add(later);
        _waiting.Add(sooner);
        _waiting.Add(sooner with { Due = _start.AddMinutes(9) });

        var first = _waiting.Next.ShouldNotBeNull();
        _waiting.Ran(first, _slow);
        var second = _waiting.Next.ShouldNotBeNull();
        _waiting.Ran(second, _slow);

        (first, second).ShouldBe((sooner, later));
        _waiting.Next.ShouldBeNull();
    }

    private void Add(string household, int runs) =>
        Enumerable.Range(0, runs).ToList().ForEach(_ => _waiting.Add(Run(household, _start.AddSeconds(_added))));

    private WaitingRun Run(string household, DateTimeOffset due)
    {
        var id = $"app-{_added++}";
        var author = new Account(household, "her");
        return new WaitingRun(new RunSubject(household, id, author), null!, due, TimeSpan.FromMinutes(5));
    }

    private string Take(Func<string, TimeSpan> held)
    {
        if (_waiting.Next is not { } run)
        {
            return "";
        }

        _waiting.Ran(run, held(run.Subject.Household));
        return run.Subject.Household;
    }

    private static List<string> Repeat(int times, Func<string> take) => [.. Enumerable.Range(0, times).Select(_ => take())];
}