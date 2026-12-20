using Shouldly;

namespace Tests.Eval.Harness;

// A real model makes a run stochastic, so a scenario declares how many of how many runs must
// pass. What it must never do is retry until green: half these assertions are negative, and a
// retry past a failure hides exactly the regression the scenario exists to catch.
public class ScenarioRunnerTests
{
    [Fact]
    public async Task AScenarioThatReachesItsThreshold_TakesNoMoreRuns()
    {
        // Two of three is met by two greens, and the third run was only ever a number on the
        // scorecard: a pass that is green anyway does not pay for it (ADR-0040).
        var launched = 0;

        var result = await ScenarioRunner.RunAsync(new RunPolicy(2, 3), _ =>
        {
            Interlocked.Increment(ref launched);
            return Task.FromResult(new RunReading([], []));
        });

        result.Passed.ShouldBeTrue();
        result.Passes.ShouldBe(2);
        result.Attempts.ShouldBe(2);
        launched.ShouldBe(2);
    }

    [Fact]
    public async Task TheRunsThatDelegated_AreCounted()
    {
        // With real workers either route is honest, so which one a model took is a finding
        // rather than a failure — and a score over runs that all stayed in place says nothing
        // about the delegated path.
        var result = await ScenarioRunner.RunAsync(new RunPolicy(1, 3) { Exhaustive = true }, index =>
            Task.FromResult(new RunReading([], []) { Delegated = index != 1 }));

        result.DelegatedRuns.ShouldBe(2);
    }

    [Fact]
    public async Task EveryRunsCallCount_ReachesTheResult()
    {
        var result = await ScenarioRunner.RunAsync(new RunPolicy(1, 2) { Exhaustive = true }, index =>
            Task.FromResult(new RunReading([], []) { Calls = index == 0 ? 9 : 31 }));

        result.Calls.ShouldBe([9, 31]);
    }

    [Fact]
    public async Task EveryRunsSeconds_ReachTheResult_InRunOrder()
    {
        var result = await ScenarioRunner.RunAsync(new RunPolicy(1, 2) { Exhaustive = true }, index =>
            Task.FromResult(new RunReading([], []) { Seconds = index == 0 ? 2.5 : 7 }));

        result.Seconds.ShouldBe([2.5, 7]);
    }

    [Fact]
    public async Task EveryRunsGrades_ReachTheResult_WhetherTheRunPassedOrNot()
    {
        // A grade is a measurement of the answer, and a run that tripped a side check still gave
        // one: a mean over the green runs alone is a mean over the runs that flattered the model.
        var result = await ScenarioRunner.RunAsync(new RunPolicy(1, 2) { Exhaustive = true }, index =>
            Task.FromResult(new RunReading(index == 0 ? ["over the ceiling"] : [], [])
            {
                Grades = [new GradeMark("accuracy", index == 0 ? 4 : 9)]
            }));

        result.Grades.Select(mark => mark.Score).ShouldBe([4d, 9d]);
    }

    [Fact]
    public async Task AFailedRunInTheFirstWave_IsReplaced_UntilTheThresholdIsMet()
    {
        var result = await ScenarioRunner.RunAsync(new RunPolicy(2, 3), index =>
            Task.FromResult(new RunReading(index == 0 ? ["a failure"] : [], [])));

        result.Passed.ShouldBeTrue();
        result.Passes.ShouldBe(2);
        result.Attempts.ShouldBe(3);
    }

    [Fact]
    public async Task TheFirstWave_IsTheThreshold_AndNoWider()
    {
        // The wave is k runs, not N: a third run in flight beside two greens is money spent on a
        // result the policy has already reached.
        var arrived = 0;
        var both = new TaskCompletionSource();

        var result = await ScenarioRunner.RunAsync(new RunPolicy(2, 3), async _ =>
        {
            if (Interlocked.Increment(ref arrived) == 2)
            {
                both.SetResult();
            }

            await both.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new RunReading([], []);
        });

        arrived.ShouldBe(2);
        result.Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task AnExhaustivePolicy_TakesEveryDeclaredRun_Together()
    {
        // What a model-bump diff asks for: every rate over N, however green the first wave was.
        var arrived = 0;
        var all = new TaskCompletionSource();

        var result = await ScenarioRunner.RunAsync(new RunPolicy(2, 3) { Exhaustive = true }, async _ =>
        {
            if (Interlocked.Increment(ref arrived) == 3)
            {
                all.SetResult();
            }

            // A run that is only reached after its predecessor returned never sees this complete.
            await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new RunReading([], []);
        });

        result.Attempts.ShouldBe(3);
        result.Passes.ShouldBe(3);
    }

    [Fact]
    public async Task AWidthNarrowerThanTheRunCount_HoldsThatManyAtOnce_AndNoMore()
    {
        var gate = new Lock();
        var inFlight = 0;
        var peak = 0;
        var wave = new TaskCompletionSource();

        var result = await ScenarioRunner.RunAsync(
            new RunPolicy(2, 4) { Width = 2, Exhaustive = true }, async _ =>
        {
            lock (gate)
            {
                inFlight++;
                peak = Math.Max(peak, inFlight);
                if (inFlight == 2)
                {
                    wave.TrySetResult();
                }
            }

            await wave.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lock (gate)
            {
                inFlight--;
            }

            return new RunReading([], []);
        });

        peak.ShouldBe(2);
        result.Attempts.ShouldBe(4);
    }

    [Fact]
    public async Task AThresholdThatBecomesUnreachable_StopsEarly_AndReportsWhatItObserved()
    {
        // At a width of one this is the whole run policy: the money a run costs is only saved by
        // not starting it, so a scenario that wants the saving asks for runs one at a time.
        var attempts = 0;

        var result = await ScenarioRunner.RunAsync(new RunPolicy(3, 4) { Width = 1 }, () =>
        {
            attempts++;
            return Task.FromResult<IReadOnlyList<string>>(["wrote to /schedules"]);
        });

        // Two failures out of four make three passes impossible; the remaining runs are not spent.
        attempts.ShouldBe(2);
        result.Passed.ShouldBeFalse();
        result.Passes.ShouldBe(0);
        result.Attempts.ShouldBe(2);
        result.Failures.ShouldContain("wrote to /schedules");
    }

    [Fact]
    public async Task ANarrowWidth_StillStopsLaunching_OnceTheThresholdIsUnreachable()
    {
        var launched = 0;

        var result = await ScenarioRunner.RunAsync(new RunPolicy(3, 4) { Width = 2 }, _ =>
        {
            Interlocked.Increment(ref launched);
            return Task.FromResult(new RunReading(["nope"], []));
        });

        // Two failures out of four make three passes impossible. A run already in flight when the
        // second one lands is money spent either way, so what a width buys back is the runs behind
        // it: the fourth is never launched.
        launched.ShouldBe(3);
        result.Attempts.ShouldBe(3);
        result.Passed.ShouldBeFalse();
    }

    [Fact]
    public async Task AClaimExercisedOnlyOnSomeRuns_IsTalliedOverThoseRunsAlone()
    {
        // Delegation is the model's own coin, so a conditional claim's denominator is the runs
        // that produced its material — a rate over all three would count the in-place runs as
        // evidence about a prompt nobody wrote.
        var result = await ScenarioRunner.RunAsync(new RunPolicy(2, 3), index =>
            Task.FromResult(index switch
            {
                0 => new RunReading([], ["subagents.prompt-is-self-contained"]),
                1 => new RunReading(["a failure"], ["subagents.prompt-is-self-contained"]),
                _ => new RunReading([], [])
            }));

        var claim = result.Conditionals.ShouldHaveSingleItem();
        claim.Claim.ShouldBe("subagents.prompt-is-self-contained");
        claim.Runs.ShouldBe(2);
        claim.Passes.ShouldBe(1);
    }

    [Fact]
    public async Task TheRateIsOverWhatWasActuallyRun_NeverOverWhatWasDeclared()
    {
        var result = await ScenarioRunner.RunAsync(new RunPolicy(2, 2) { Width = 1 }, () =>
            Task.FromResult<IReadOnlyList<string>>(["nope"]));

        result.Attempts.ShouldBe(1);
        result.Rate.ShouldBe(0);
    }

    [Fact]
    public async Task ARunThatThrows_FailsTheScenario_AndItsSiblingsAreStillAwaited()
    {
        // Runs in flight together are runs whose exceptions all have to land somewhere: one left
        // unobserved is a crash on the finalizer thread, in a different test, minutes later.
        var settled = 0;

        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            ScenarioRunner.RunAsync(new RunPolicy(2, 3) { Exhaustive = true }, async index =>
            {
                await Task.Yield();
                Interlocked.Increment(ref settled);
                throw new InvalidOperationException($"run {index} could not arm its timer");
            }));

        settled.ShouldBe(3);
        // The earliest run's, so the same broken stack reports the same message every time.
        thrown.Message.ShouldBe("run 0 could not arm its timer");
    }
}