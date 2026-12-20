using Domain.DTOs;
using Domain.Prompts;
using Infrastructure.Agents.ChatClients;
using Tests.Eval.Harness;
using Tests.Eval.Sugary;

namespace Tests.Eval;

// The run-wide accumulator behind every EvalScorecard instance. Scenario classes run as parallel
// xUnit collections, each disposing its own fixture whenever its last theory finishes — so every
// write is a rewrite of everything recorded so far, and the last fixture to finish leaves the
// whole run behind, never its own slice.
// The suite defaults to the real one; the ledger tests hand in a synthetic suite because the
// coverage precedence has pairs (a claim both cited and guarded) the real data does not draw.
public sealed class ScorecardLedger(IReadOnlyList<Scenario>? suite = null)
{
    private IReadOnlyList<Scenario> Suite => suite ?? EvalSuite.All;

    private readonly Dictionary<EvalTier, TierState> _tiers = [];
    private readonly List<SugaryReading> _benchmark = [];
    private bool _described;
    private readonly Lock _gate = new();
    private ServedRoute? _route;

    // The benchmark meals a Sugary pass estimated, filed beside that tier's scenarios.
    public void RecordBenchmark(IReadOnlyList<SugaryReading> readings, bool described = false)
    {
        lock (_gate)
        {
            StateOf(EvalTier.Sugary);
            _benchmark.AddRange(readings);
            _described = described;
        }
    }

    private TierState StateOf(EvalTier tier)
    {
        if (!_tiers.TryGetValue(tier, out var state))
        {
            state = new TierState([], []);
            _tiers[tier] = state;
        }

        return state;
    }

    public void Record(EvalTier tier, Scenario scenario, ScenarioResult result)
    {
        lock (_gate)
        {
            var state = StateOf(tier);

            // The scenario's own claims ride its rate whole; the conditional ones arrive already
            // tallied over the runs that gave them material, which is a different denominator.
            state.Outcomes.AddRange(scenario.Claims
                .Concat(scenario.Judged.Select(check => check.Claim))
                .Select(claim => new ClaimOutcome(
                    claim, result.Passes, result.Attempts, result.SkillNotLoaded, result.RuleIgnored)
                {
                    Loaders = result.Loaders
                })
                .Concat(result.Conditionals));
            // The scenario's own rate, cited or not: a guard's drift is only a diff if the guard
            // has a number.
            state.Scenarios.Add(new ScenarioOutcome(
                scenario.Name, result.Passes, result.Attempts, result.SkillNotLoaded, result.RuleIgnored,
                result.Spend)
            {
                Agent = scenario.AgentId,
                Kinds = result.Kinds,
                Loaders = result.Loaders,
                Grades = result.Grades,
                Group = scenario.Group,
                Calls = scenario.CeilingReported ? result.Calls : [],
                CallCeiling = scenario.CeilingReported ? scenario.CallCeiling : null,
                Seconds = result.Seconds,
                DelegatedRuns = scenario.Workers == WorkerMode.Real ? result.DelegatedRuns : null,
                PreloadOutcomes = result.PreloadOutcomes,
                Screens = result.Screens
            });
        }
    }

    // The judge that preloaded, from a recording's own answers, as the route is: "off" on the
    // file until one is seen, which is what a pass with no key writes.
    public void ObservePreload(string? model)
    {
        lock (_gate)
        {
            _preloadModel = model ?? _preloadModel;
        }
    }

    private string? _preloadModel;

    // The route that served the pass. It comes from a recording rather than from configuration:
    // an upgrade that changed nothing in appsettings still changes this, which is the whole point.
    public void Observe(ServedRoute? route)
    {
        lock (_gate)
        {
            _route = route ?? _route;
        }
    }

    public void WriteAll(string directory, Func<ServedRoute?, Task<ServedRoute?>> resolve)
    {
        lock (_gate)
        {
            if (_tiers.Count == 0)
            {
                // Nothing ran — the gate was closed, or every scenario skipped. A scorecard of
                // nothing would look like a pass with no claims, which is worse than no file.
                return;
            }

            // Resolved once and kept: the first write pays the provider lookup, and every later
            // fixture's dispose presents a route already carrying its name.
            _route = resolve(_route).GetAwaiter().GetResult();

            foreach (var (tier, state) in _tiers)
            {
                // Every declared claim, seeded at nothing, so a claim no scenario exercised
                // appears with a null rate rather than being absent — absent reads as "there is
                // no such claim", which is the one thing the file must not say.
                // The research tier cites none of them and can exercise none of them: a hundred
                // null rows there would say the family is missing coverage it was never after.
                // The Sugary tier can exercise only what the sugary agent's scenarios test.
                var seeded = Claimable(tier)
                    .Select(claim => new ClaimOutcome(claim.Id, 0, 0))
                    .Concat(state.Outcomes)
                    .ToList();

                // Scenarios the same way as claims: one that did not run appears at a null rate
                // rather than being absent, so a filtered pass is legible as a filtered pass.
                // What this tier could have run, and no more: the research family belongs to its
                // own tier's file and to no other.
                var scenarios = Suite
                    .Where(scenario => Runs(tier, scenario))
                    .Select(scenario => new ScenarioOutcome(scenario.Name, 0, 0) { Agent = scenario.AgentId })
                    .Concat(state.Scenarios)
                    .ToList();

                Scorecard.Write(
                    directory, tier, _route, seeded, scenarios,
                    tier == EvalTier.Research ? null : Coverage(), preloadModel: _preloadModel,
                    benchmark: tier == EvalTier.Sugary && _benchmark.Count > 0 ? SugaryScore.Json(_benchmark, _described) : null,
                    variant: tier == EvalTier.Sugary && _described ? "described" : null);
            }
        }
    }

    // Which scenarios a tier's file accounts for: the research family its own; the Sugary tier
    // the sugary agent's, which also guard its prompt in every full pass; every other tier the rest.
    private static bool Runs(EvalTier tier, Scenario scenario) => tier switch
    {
        EvalTier.Research => scenario.Tier == EvalTier.Research,
        EvalTier.Sugary => scenario.AgentId == SugaryBenchmark.Agent,
        _ => scenario.Tier != EvalTier.Research
    };

    private IEnumerable<PromptClaim> Claimable(EvalTier tier)
    {
        if (tier != EvalTier.Sugary)
        {
            return tier == EvalTier.Research ? [] : PromptManifest.Claims;
        }

        var tested = Suite.Where(scenario => Runs(tier, scenario))
            .SelectMany(scenario => scenario.Claims
                .Concat(scenario.Judged.Select(check => check.Claim))
                .Concat(scenario.Guards.Select(guard => guard.Claim)))
            .ToHashSet();
        return PromptManifest.Claims.Where(claim => tested.Contains(claim.Id));
    }

    // How each declared claim is covered, from the same two sources the coverage tests read: a
    // scenario citing it, or its typed exemption. The scorecard row then says what a null rate
    // means — never tested, waiting on a fixture, a judgement, or a rule the deployment does not
    // follow — instead of leaving the reader to guess.
    private IReadOnlyDictionary<string, string> Coverage()
    {
        var cited = Suite.SelectMany(s => s.Claims).ToHashSet();
        var judged = Suite.SelectMany(s => s.Judged.Select(check => check.Claim)).ToHashSet();
        // "conditional" is a citation with a smaller denominator: the claim is tested on every
        // run that produces its material, so its null rate means "no run delegated this pass"
        // rather than "nothing tests this".
        var conditional = Suite
            .SelectMany(s => s.IfDelegated.SelectMany(c =>
                c.Claims.Concat(c.Judged.Select(check => check.Claim))))
            .ToHashSet();
        // "guarded" ranks below every citation flavour and above the exemptions: the claim is
        // asserted every run, it just proves the model rather than the prompt. A claim both
        // cited and guarded is a truth, and the strongest true statement wins.
        var guarded = Suite.SelectMany(s => s.Guards.Select(guard => guard.Claim)).ToHashSet();

        return PromptManifest.Claims.ToDictionary(
            claim => claim.Id,
            claim => cited.Contains(claim.Id)
                ? "cited"
                : judged.Contains(claim.Id)
                    ? "judged"
                    : conditional.Contains(claim.Id)
                        ? "conditional"
                        : guarded.Contains(claim.Id)
                            ? "guarded"
                            : ClaimExemptions.Reasons.TryGetValue(claim.Id, out var exemption)
                                ? Spelled(exemption.Kind)
                                : "uncovered");
    }

    private static string Spelled(ExemptionKind kind) => kind.ToString().ToLowerInvariant();

    private sealed record TierState(List<ClaimOutcome> Outcomes, List<ScenarioOutcome> Scenarios);
}