using System.Runtime.ExceptionServices;

namespace Tests.Eval.Harness;

// k of N, with no retry-until-green anywhere in it. The runs of one scenario go out together up
// to the policy's width, because they are independent of each other and only their number is
// declared; what stays serial is the decision to launch, so a threshold already met, or one that
// has become unreachable, stops the runs nobody has started yet.
public static class ScenarioRunner
{
    public static Task<ScenarioResult> RunAsync(
        RunPolicy policy, Func<Task<IReadOnlyList<string>>> run) =>
        RunAsync(policy, async _ => new RunReading(await run(), []));

    public static async Task<ScenarioResult> RunAsync(
        RunPolicy policy, Func<int, Task<RunReading>> run)
    {
        // Kept by the run's own number rather than by arrival, so which run explains a failure —
        // and which failures a scorecard reads — does not depend on which finished first.
        var readings = new RunReading?[policy.N];
        var faults = new Exception?[policy.N];
        var running = new List<Task<int>>();
        var width = Math.Max(1, policy.Width);
        var launched = 0;
        var completed = 0;
        var passes = 0;
        var faulted = false;

        // A loop rather than LINQ: what may be launched depends on what has already come back.
        while (true)
        {
            while (launched < policy.N
                   && running.Count < width
                   && !faulted
                   // Met, counting the runs in flight as green the way the unreachable check
                   // below does: the runs past the threshold are a denominator, not evidence,
                   // and are only taken when the policy asks for every one of them.
                   && (policy.Exhaustive || passes + running.Count < policy.K)
                   // Unreachable, not merely behind: even if everything still owed came back
                   // green, it could not reach k. The runs already in flight are counted as
                   // green here, because they are owed and nothing can be learned by guessing.
                   && passes + (policy.N - completed) >= policy.K)
            {
                running.Add(attempt(launched++));
            }

            if (running.Count == 0)
            {
                break;
            }

            var finished = await Task.WhenAny(running);
            running.Remove(finished);
            completed++;

            var index = await finished;
            if (faults[index] is not null)
            {
                faulted = true;
            }
            else if (readings[index]!.Failures.Count == 0)
            {
                passes++;
            }
        }

        // Every launched run has been awaited by now, so a second failure cannot come back
        // unobserved and land on the finalizer thread inside somebody else's test.
        if (faults.FirstOrDefault(fault => fault is not null) is { } first)
        {
            ExceptionDispatchInfo.Capture(first).Throw();
        }

        var taken = readings.OfType<RunReading>().ToList();

        return new ScenarioResult(
            passes >= policy.K, passes, completed,
            [.. taken.SelectMany(reading => reading.Failures)])
        {
            Conditionals = Tallied(taken),
            Kinds = [.. taken.Select(reading => reading.Kind).OfType<FailureKind>()],
            Loaders = [.. taken.Select(reading => reading.Loader)],
            Spend = Spend.Sum(taken.Select(reading => reading.Spend)),
            Grades = [.. taken.SelectMany(reading => reading.Grades)],
            DelegatedRuns = taken.Count(reading => reading.Delegated),
            Calls = [.. taken.Select(reading => reading.Calls)],
            Seconds = [.. taken.Select(reading => reading.Seconds)],
            PreloadOutcomes = Summed(taken.Select(reading => reading.PreloadOutcomes)),
            Screens = ExecScreenTally.Sum(taken.Select(reading => reading.Screens))
        };

        // The run's number travels with it so its reading lands in its own slot; the exception it
        // failed with is carried rather than thrown, so the loop can drain its siblings first.
        async Task<int> attempt(int index)
        {
            try
            {
                readings[index] = await run(index);
            }
            catch (Exception e)
            {
                faults[index] = e;
            }

            return index;
        }
    }

    public static IReadOnlyDictionary<string, int> Summed(IEnumerable<IReadOnlyDictionary<string, int>> counts) =>
        counts
            .SelectMany(c => c)
            .GroupBy(entry => entry.Key)
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value));

    // A conditional claim's denominator is the runs that produced its material, so the tally is
    // per claim rather than per scenario: the runs that did the work in place are not evidence
    // about a prompt nobody wrote.
    private static IReadOnlyList<ClaimOutcome> Tallied(IReadOnlyList<RunReading> readings) =>
        readings
            .SelectMany(reading => reading.Exercised
                .Select(claim => (Claim: claim, Passed: reading.Failures.Count == 0, reading.Kind)))
            .GroupBy(o => o.Claim)
            .Select(group => new ClaimOutcome(group.Key, group.Count(o => o.Passed), group.Count())
            {
                // Every kind, not a count of two of them: a kind added to the enum reaches the
                // scorecard by being carried here rather than by growing another count.
                Kinds = [.. group.Select(o => o.Kind).OfType<FailureKind>()]
            })
            .ToList();
}

// What one run reported: everything that failed, the conditional claims whose material the run
// actually produced, and which kind of red it was — null on a green run.
public sealed record RunReading(
    IReadOnlyList<string> Failures, IReadOnlyList<string> Exercised, FailureKind? Kind = null)
{
    // What the run paid for, agent turns and judge verdicts together.
    public Spend Spend { get; init; } = Spend.Nothing;

    // Who loaded the required skill, if the scenario requires one.
    public Loader Loader { get; init; } = Loader.None;

    public IReadOnlyDictionary<string, int> PreloadOutcomes { get; init; } = new Dictionary<string, int>();

    // What the exec screen was asked over the run, and what it put to the (auto-approving) person.
    public ExecScreenTally Screens { get; init; } = ExecScreenTally.None;

    // The run's score on each graded dimension, whether or not it passed.
    public IReadOnlyList<GradeMark> Grades { get; init; } = [];

    // The run handed work to a worker.
    public bool Delegated { get; init; }

    // What the run cost in calls, the agent's and its workers'.
    public int Calls { get; init; }

    // How long the person waited for the turn, in seconds: the turn alone, not the stack standing up.
    public double Seconds { get; init; }
}

public sealed record ScenarioResult(
    bool Passed, int Passes, int Attempts, IReadOnlyList<string> Failures)
{
    // Over what was actually run. A scenario that stopped early has a rate over the runs it took,
    // and saying so is the difference between a partial result and an invented one.
    public double Rate => Attempts == 0 ? 0 : (double)Passes / Attempts;

    // Conditional claims, each over the runs that exercised it rather than over Attempts.
    public IReadOnlyList<ClaimOutcome> Conditionals { get; init; } = [];

    // One kind per failed run, in run order. Counted onto the scorecard so a red says which half
    // of a skill to edit without opening a dump.
    public IReadOnlyList<FailureKind> Kinds { get; init; } = [];

    public int SkillNotLoaded => Kinds.Count(kind => kind == FailureKind.SkillNotLoaded);

    // One loader per run taken, in run order, for the scorecard's split.
    public IReadOnlyList<Loader> Loaders { get; init; } = [];

    public int LoadedByHost => Loaders.Count(loader => loader == Loader.Host);

    public int LoadedByModel => Loaders.Count(loader => loader == Loader.Model);

    public int LoadedByNobody => Loaders.Count(loader => loader == Loader.Nobody);

    // Every judgment's outcome over the runs taken, so the scorecard can say whether the judge
    // abstained, timed out or errored rather than only whether it preloaded.
    public IReadOnlyDictionary<string, int> PreloadOutcomes { get; init; } = new Dictionary<string, int>();

    // Over every run taken, so a scenario's row prices the scenario and not one of its runs.
    public Spend Spend { get; init; } = Spend.Nothing;

    public int RuleIgnored => Kinds.Count(kind => kind == FailureKind.RuleIgnored);

    // Over every run taken.
    public ExecScreenTally Screens { get; init; } = ExecScreenTally.None;

    // Every mark of every run taken, in run order.
    public IReadOnlyList<GradeMark> Grades { get; init; } = [];

    // How many of the runs taken handed work to a worker.
    public int DelegatedRuns { get; init; }

    // One count per run taken, in run order.
    public IReadOnlyList<int> Calls { get; init; } = [];

    // Every run's wait in seconds, in run order.
    public IReadOnlyList<double> Seconds { get; init; } = [];
}