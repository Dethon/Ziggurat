using System.Collections.Concurrent;
using Infrastructure.Agents.ChatClients;
using Shouldly;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;
using Tests.Eval.Scenarios;
using Tests.Eval.Sugary;

namespace Tests.Eval;

// Every scenario in the suite, in one list. A scenario that is not here is not run, and the
// coverage test reads the same list — so a claim cannot be reported as covered by a scenario
// nothing executes.
public static class EvalSuite
{
    public static IReadOnlyList<Scenario> All =>
    [
        .. TimerScenarios.All,
        .. MechanismScenarios.All,
        .. VoiceScenarios.All,
        .. HouseholdVoiceScenarios.All,
        .. HomeAssistantScenarios.All,
        .. WatchScenarios.All,
        .. GlucoseWatchScenarios.All,
        .. VaultScenarios.All,
        .. MountScenarios.All,
        .. ShellScenarios.All,
        .. VisualScenarios.All,
        .. DelegationScenarios.All,
        .. MemoryScenarios.All,
        .. MusicScenarios.All,
        .. WebScenarios.All,
        .. WebInteractionScenarios.All,
        .. LookupScenarios.All,
        .. SugaryScenarios.All,
        .. AppScenarios.All,
        .. MailScenarios.All,
        .. ResearchScenarios.All
    ];

    public static Scenario ByName(string name) =>
        All.FirstOrDefault(s => s.Name == name)
        ?? throw new InvalidOperationException($"No scenario named '{name}'.");

    public static TheoryData<string> Named(EvalTier tier) =>
        Named(OfTier(tier));

    // The changed tier's shards hold a placeholder when the diff selected nothing for them: a
    // theory with no rows fails discovery, and a row that skips is a tier that is present.
    public static TheoryData<string> Named(EvalTier tier, int shard, int of) =>
        Named(tier, OfTier(tier), shard, of);

    // The same rule with the tier's scenarios handed in, so a test can state what a diff selected
    // instead of asking the process — which is the caller's shell, not a claim about this code.
    public static TheoryData<string> Named(
        EvalTier tier, IEnumerable<Scenario> ofTier, int shard, int of)
    {
        var scenarios = ofTier.ToList();
        return tier == EvalTier.Changed && !scenarios.Where((_, index) => index % of == shard).Any()
            ? new TheoryData<string> { EvalChanges.NothingSelected }
            : Named(scenarios, shard, of);
    }

    private static IEnumerable<Scenario> OfTier(EvalTier tier) => tier switch
    {
        // Everything but the research family, which measures a model rather than guards a
        // prompt and is paid for only when asked for by name.
        EvalTier.Full => All.Where(s => s.Tier != EvalTier.Research),
        EvalTier.Changed => EvalChanges.Selected,
        // The sugary agent's own scenarios, which a full pass also takes: the Sugary tier runs
        // them again on the model it is scoring, beside the benchmark meals.
        EvalTier.Sugary => All.Where(s => s.AgentId == SugaryBenchmark.Agent),
        _ => All.Where(s => s.Tier == tier)
    };

    // Part of a family, for the families too long to be one class. A class's scenarios run one
    // after another, so the longest class is the tail every other class's slots wait on — an
    // eleven-scenario family took longer by itself than the rest of the pass needs. Round-robin,
    // so a scenario added to a split family lands wherever keeps the shards even.
    public static TheoryData<string> Named(IEnumerable<Scenario> family, int shard, int of) =>
        Named(family.Where((_, index) => index % of == shard));

    // One family's worth, for the full-tier classes: xUnit parallelizes across collections and a
    // class is one collection, so a class per family is what puts scenarios in flight at once.
    public static TheoryData<string> Named(IEnumerable<Scenario> family)
    {
        var data = new TheoryData<string>();
        family.Select(s => s.Name).ToList().ForEach(name => data.Add(name));
        return data;
    }

    // What both tiers do, so that the only thing separating them is the threshold they ask for and
    // the tier they file their scorecard under.
    public static async Task AssertAsync(
        string name, EvalTier tier, Func<Scenario, RunPolicy> policy, EvalScorecard scorecard)
    {
        Skip.IfNot(EvalGate.IsArmed, EvalGate.Reason);
        Skip.If(EvalGate.ApiKey is null, "openRouter:apiKey is not set in user secrets");
        Skip.IfNot(EvalGate.Selects(name), $"{EvalGate.OnlyVariable} narrows this pass to other scenarios");
        Skip.If(name == EvalChanges.NothingSelected,
            $"the changed tier runs what a diff touched: set {EvalChanges.Variable}=<ref> (or 1 for master)");
        // The Sugary tier scores a model by name, its scenarios as much as its benchmark meals.
        var unnamed = tier == EvalTier.Sugary
            ? SugaryBenchmark.WhyNot(true, EvalGate.ApiKey, Environment.GetEnvironmentVariable(EvalModel.Variable), 0)
            : null;
        Skip.If(unnamed is not null, unnamed);

        var scenario = ByName(name);
        var outcome = await RunAsync(scenario, EvalRuns.Applied(policy(scenario)));

        scorecard.Record(tier, scenario, outcome.Result);
        scorecard.Observe(outcome.Route);
        scorecard.ObservePreload(outcome.PreloadModel);

        outcome.Result.Passed.ShouldBeTrue(
            outcome.Failure ?? $"'{name}' failed with no dump written");
    }

    // One scenario's runs, at whichever threshold the tier asks for, with a dump written by every
    // run that failed rather than by the last one taken.
    public static async Task<EvalOutcome> RunAsync(Scenario scenario, RunPolicy policy)
    {
        // The runs are in flight together, so what each one saw is filed under its own number and
        // read back in that order afterwards: "the first failure" has to mean the same run every
        // time, not whichever one happened to come back first.
        var recordings = new ConcurrentDictionary<int, Recording>();
        var observations = new ConcurrentDictionary<int, IReadOnlyList<string>>();

        var result = await ScenarioRunner.RunAsync(policy, async index =>
        {
            var recording = await EvalRun.ExecuteAsync(scenario);
            recordings[index] = recording;
            var observed = ScenarioChecks.Failures(scenario, recording);
            // The judged checks, on runs the deterministic ones pass: a verdict fails the run
            // like any other check, and a judge is never paid to grade a run already red.
            if (observed.Count == 0 && ScenarioChecks.JudgedNow(scenario, recording).Count > 0)
            {
                observed = await Judge.FailuresAsync(scenario, recording, EvalGate.ApiKey ?? "");
            }

            if (observed.Count > 0)
            {
                observations[index] = observed;
            }

            // An app it built is kept beside all that led to it, green or not: it is what the run was for,
            // and it is gone with the stack.
            if (scenario.BuildsApp is not null)
            {
                BuiltAppLog.Write(FailureDump.DefaultDirectory, new FailedRun(
                    scenario, recording, EvalRun.Decorated(scenario), null, observed,
                    ScenarioChecks.KindOf(scenario, recording, observed)));
            }

            // Marked whether or not the run passed, and before the spend is read: the graders
            // are paid for out of the run's key and their bill is the run's.
            var grades = await Grading.MarksAsync(scenario, recording, EvalGate.ApiKey ?? "");
            if (scenario.Graded.Count > 0)
            {
                // What was marked, kept beside the marks: a graded run rarely fails its
                // contract, so nothing else would hold its reply.
                ReplyLog.Write(FailureDump.DefaultDirectory, scenario, recording, grades, index);
            }

            return new RunReading(
                observed, ScenarioChecks.Exercised(scenario, recording),
                ScenarioChecks.KindOf(scenario, recording, observed))
            {
                Spend = recording.Spend,
                Grades = grades,
                Delegated = recording.Delegations.Count > 0,
                Calls = ScenarioChecks.Calls(recording),
                Seconds = recording.Elapsed.TotalSeconds,
                Loader = ScenarioChecks.LoaderOf(scenario, recording),
                PreloadOutcomes = recording.PreloadOutcomes,
                Screens = recording.Screens
            };
        });

        var route = recordings.OrderBy(run => run.Key)
            .Select(run => run.Value.Route)
            .LastOrDefault(served => served is not null);
        var preloadModel = recordings.OrderBy(run => run.Key)
            .Select(run => run.Value.PreloadModel)
            .LastOrDefault(model => model is not null);

        if (observations.IsEmpty)
        {
            // The raw route travels on: a clean pass writes nothing, so nothing here needs the
            // provider's name yet and nothing pays a request for it.
            return new EvalOutcome(result, null, route, preloadModel);
        }

        // Every failed run is dumped, in the order the runs were taken, each with the route of the
        // run being explained rather than of the last run taken: under k of N they are different
        // runs and can be different endpoints.
        var failed = await Task.WhenAll(observations.OrderBy(run => run.Key).Select(async run =>
        {
            var recording = recordings[run.Key];
            return new FailedRun(
                scenario,
                recording,
                EvalRun.Decorated(scenario),
                await ProviderLookup.ResolveAsync(recording.Route, EvalGate.ApiKey ?? ""),
                [$"passed {result.Passes} of {result.Attempts} runs, needed {policy.K}", .. run.Value],
                ScenarioChecks.KindOf(scenario, recording, run.Value));
        }));

        // A pass with failed runs inside it dumps them under flakes/ and reports nothing; a
        // failed scenario dumps beside the scorecard and the first run's is the test's failure.
        var message = FailureDump.Describe(FailureDump.DefaultDirectory, failed, result.Passed);

        return new EvalOutcome(result, message, route, preloadModel);
    }
}

public sealed record EvalOutcome(ScenarioResult Result, string? Failure, ServedRoute? Route, string? PreloadModel = null);