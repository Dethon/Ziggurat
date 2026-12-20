using System.Text.Json;
using Infrastructure.Agents.ChatClients;
using Shouldly;
using Tests.Eval.Harness;

namespace Tests.Eval;

// The scenario classes run as parallel collections, each disposing its own fixture whenever its
// last theory finishes — so the file must be a rewrite of everything recorded so far, never the
// disposer's own slice.
public class ScorecardLedgerTests : IDisposable
{
    private readonly string _output = Directory.CreateTempSubdirectory("eval-ledger").FullName;
    private readonly ScorecardLedger _ledger = new();

    private static readonly Scenario _first = EvalSuite.All.First();
    private static readonly Scenario _last = EvalSuite.All.Last();

    public void Dispose() => Directory.Delete(_output, recursive: true);

    [Fact]
    public void RecordingsFromTwoFixtures_LandInOneFile()
    {
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 2, 3, []));
        _ledger.WriteAll(_output, Unresolved);

        _ledger.Record(EvalTier.Full, _last, new ScenarioResult(true, 1, 1, []));
        _ledger.WriteAll(_output, Unresolved);

        var scenarios = Read("scorecard-full.json").GetProperty("scenarios");

        scenarios.GetProperty(_first.Name).GetProperty("runs").GetInt32().ShouldBe(3);
        scenarios.GetProperty(_last.Name).GetProperty("runs").GetInt32().ShouldBe(1);
    }

    [Fact]
    public void AResultsSpend_RidesItsScenarioRow()
    {
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 2, 2, [])
        {
            Spend = Spend.Of("m", new ModelSpend(0.25m, 40_000, 30_000, 800, 4))
        });
        _ledger.WriteAll(_output, Unresolved);

        var spend = Read("scorecard-full.json").GetProperty("scenarios")
            .GetProperty(_first.Name).GetProperty("spend");

        spend.GetProperty("cost").GetDecimal().ShouldBe(0.25m);
        spend.GetProperty("cacheShare").GetDouble().ShouldBe(0.75, 0.001);
    }

    [Fact]
    public void AResultsSeconds_RideItsScenarioRow()
    {
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 2, 2, []) { Seconds = [3, 5] });
        _ledger.WriteAll(_output, Unresolved);

        Read("scorecard-full.json").GetProperty("scenarios").GetProperty(_first.Name)
            .GetProperty("seconds").GetProperty("median").GetDouble().ShouldBe(4, 0.001);
    }

    // A scorecard seeds what its tier could have run, so that what did not run shows at a null
    // rate. The research tier runs its own family and cites no claim; seeded with the whole
    // suite it declared ninety scenarios and every prompt claim, none of which it can exercise.
    [Fact]
    public void AResearchPass_DeclaresItsOwnRungsAndNoClaims_AndAFullPassDeclaresNoneOfThem()
    {
        var rung = EvalSuite.All.First(s => s.Tier == EvalTier.Research);
        _ledger.Record(EvalTier.Research, rung, new ScenarioResult(true, 3, 3, []));
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        _ledger.WriteAll(_output, Unresolved);

        var research = Read("scorecard-research.json");
        research.GetProperty("summary").GetProperty("scenarios").GetProperty("declared").GetInt32()
            .ShouldBe(EvalSuite.All.Count(s => s.Tier == EvalTier.Research));
        research.GetProperty("claims").EnumerateObject().ShouldBeEmpty();
        research.GetProperty("scenarios").TryGetProperty(_first.Name, out _).ShouldBeFalse();

        Read("scorecard-full.json").GetProperty("scenarios").TryGetProperty(rung.Name, out _).ShouldBeFalse();
    }

    // The Sugary tier scores a model on the benchmark meals beside the sugary agent's own
    // scenarios, and is compared across models like the research tier: one file per model, the
    // benchmark's figures in it, and nothing of any other agent's.
    [Fact]
    public void ASugaryPass_IsFiledUnderItsModel_WithTheBenchmarkBesideTheSugaryAgentsScenarios()
    {
        var meal = new Sugary.SugaryCase { Name = "n5k 1: rice", Set = "n5k", Photos = ["photos/n5k-1.jpg"], Carbs = 20, Grams = 200 };
        _ledger.RecordBenchmark([Sugary.SugaryReading.Of(meal, null, TimeSpan.Zero, Spend.Nothing, 1, 1)]);
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        _ledger.Observe(new ServedRoute("google/gemini-3.8-flash", "Google"));
        _ledger.WriteAll(_output, Unresolved);

        var card = Read("scorecard-sugary-google-gemini-3.8-flash.json");
        card.GetProperty("tier").GetString().ShouldBe("sugary");
        card.GetProperty("benchmark").GetProperty("overall").GetProperty("meals").GetInt32().ShouldBe(1);
        card.GetProperty("benchmark").GetProperty("meals")[0].GetProperty("failure").GetString()
            .ShouldBe("The model returned no answer.");

        var sugarys = EvalSuite.All.Where(s => s.AgentId == Sugary.SugaryBenchmark.Agent).ToList();
        card.GetProperty("scenarios").EnumerateObject().Select(row => row.Name)
            .ShouldBe(sugarys.Select(s => s.Name), ignoreOrder: true);
        card.GetProperty("claims").EnumerateObject().Select(row => row.Name)
            .ShouldBe(sugarys.SelectMany(s => s.Claims.Concat(s.Judged.Select(check => check.Claim))
                .Concat(s.Guards.Select(guard => guard.Claim))).Distinct(), ignoreOrder: true);

        Read("scorecard-full.json").TryGetProperty("benchmark", out _).ShouldBeFalse();
        card.GetProperty("benchmark").GetProperty("described").GetBoolean().ShouldBeFalse();
    }

    // A described pass measures something else than the photo alone, so it is filed apart and never
    // overwrites the model's photo-only scorecard.
    [Fact]
    public void ADescribedSugaryPass_IsFiledApartFromThePhotoOnlyOne()
    {
        var meal = new Sugary.SugaryCase { Name = "n5k 1: rice", Set = "n5k", Photos = ["photos/n5k-1.jpg"], Carbs = 20, Grams = 200 };
        _ledger.RecordBenchmark([Sugary.SugaryReading.Of(meal, null, TimeSpan.Zero, Spend.Nothing, 1, 1)], described: true);
        _ledger.Observe(new ServedRoute("google/gemini-3.8-flash", "Google"));
        _ledger.WriteAll(_output, Unresolved);

        Read("scorecard-sugary-described-google-gemini-3.8-flash.json")
            .GetProperty("benchmark").GetProperty("described").GetBoolean().ShouldBeTrue();
        File.Exists(Path.Combine(_output, "scorecard-sugary-google-gemini-3.8-flash.json")).ShouldBeFalse();
    }

    [Fact]
    public void NothingRecorded_WritesNoFile()
    {
        _ledger.WriteAll(_output, Unresolved);

        Directory.EnumerateFiles(_output).ShouldBeEmpty();
    }

    [Fact]
    public void EachTier_FilesUnderItsOwnName()
    {
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 3, 3, []));
        _ledger.Record(EvalTier.Smoke, _first, new ScenarioResult(true, 1, 1, []));
        _ledger.WriteAll(_output, Unresolved);

        Read("scorecard-full.json").GetProperty("scenarios").GetProperty(_first.Name)
            .GetProperty("runs").GetInt32().ShouldBe(3);
        Read("scorecard-smoke.json").GetProperty("scenarios").GetProperty(_first.Name)
            .GetProperty("runs").GetInt32().ShouldBe(1);
    }

    [Fact]
    public void AClaimNoScenarioRan_StillAppears_AtANullRate()
    {
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 3, 3, []));
        _ledger.WriteAll(_output, Unresolved);

        var claims = Read("scorecard-full.json").GetProperty("claims");
        var untouched = EvalSuite.All.SelectMany(s => s.Claims).First(c => !_first.Claims.Contains(c));

        claims.GetProperty(untouched).GetProperty("rate").ValueKind.ShouldBe(JsonValueKind.Null);
        claims.GetProperty(untouched).GetProperty("coverage").GetString().ShouldBe("cited");
    }

    [Fact]
    public void AConditionalClaim_IsTalliedOverItsOwnRuns_NotTheScenarios()
    {
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 3, 3, [])
        {
            Conditionals = [new ClaimOutcome("subagents.prompt-is-self-contained", 1, 2)]
        });
        _ledger.WriteAll(_output, Unresolved);

        var claim = Read("scorecard-full.json").GetProperty("claims")
            .GetProperty("subagents.prompt-is-self-contained");
        claim.GetProperty("runs").GetInt32().ShouldBe(2);
        claim.GetProperty("passes").GetInt32().ShouldBe(1);
    }

    [Fact]
    public void AConditionallyCitedClaim_IsCoveredAsConditional()
    {
        // "conditional" is what tells the reader a null rate means "no run delegated this pass"
        // rather than "nothing tests this": the claim is wired, its denominator is just not
        // every run the scenario took.
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        _ledger.WriteAll(_output, Unresolved);

        Read("scorecard-full.json").GetProperty("claims")
            .GetProperty("subagents.prompt-is-self-contained")
            .GetProperty("coverage").GetString().ShouldBe("conditional");
    }

    [Fact]
    public void AClaimGuardedAndCitedByNothing_IsCoveredAsGuarded()
    {
        // "guarded" is what tells the reader a null rate on an uncited claim means "asserted
        // every run, never proven to earn the citation" rather than "nothing tests this". It
        // outranks the exemption spelling: a guard is not backlog.
        var claim = Domain.Prompts.TimerPrompt.DurationIsACountdown.Id;
        var ledger = new ScorecardLedger([Synthetic(guards: [claim])]);

        ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        ledger.WriteAll(_output, Unresolved);

        Read("scorecard-full.json").GetProperty("claims").GetProperty(claim)
            .GetProperty("coverage").GetString().ShouldBe("guarded");
    }

    [Fact]
    public void AClaimBothCitedAndGuarded_IsCoveredAsCited()
    {
        // The pair is a truth — one scenario demonstrated red, another asserts the same
        // behaviour as a side condition — so the strongest true statement wins.
        var claim = Domain.Prompts.CountdownTimersSkill.CreatedAtItsOwnPath.Id;
        var ledger = new ScorecardLedger(
            [Synthetic(cites: [claim]), Synthetic(guards: [claim])]);

        ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        ledger.WriteAll(_output, Unresolved);

        Read("scorecard-full.json").GetProperty("claims").GetProperty(claim)
            .GetProperty("coverage").GetString().ShouldBe("cited");
    }

    [Fact]
    public void AClaimGuardedAndConditionallyCited_IsCoveredAsConditional()
    {
        // Guard ranks below every citation flavour: a conditional citation still tests the
        // claim on every run that produces its material, which a guard never claims to.
        var claim = Domain.Prompts.SubAgentPrompt.PromptIsSelfContained.Id;
        var ledger = new ScorecardLedger(
            [Synthetic(conditionals: [claim]), Synthetic(guards: [claim])]);

        ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        ledger.WriteAll(_output, Unresolved);

        Read("scorecard-full.json").GetProperty("claims").GetProperty(claim)
            .GetProperty("coverage").GetString().ShouldBe("conditional");
    }

    [Fact]
    public void TheResidualExemptions_ReadTheKindTheirProseEarns()
    {
        // The three claims no scenario owns: the probe rule is deliberately not required, the
        // two reply-shape rules await a scenario about them. Each is diffusely asserted
        // meanwhile, which the reasons record — but the coverage string is the backlog's triage.
        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 1, 1, []));
        _ledger.WriteAll(_output, Unresolved);

        var claims = Read("scorecard-full.json").GetProperty("claims");

        claims.GetProperty(Domain.Prompts.WebBrowsingPrompt.NoProbeCalls.Id)
            .GetProperty("coverage").GetString().ShouldBe("unfalsifiable");
        claims.GetProperty(Domain.Prompts.VoicePrompt.OneSentenceTwelveWords.Id)
            .GetProperty("coverage").GetString().ShouldBe("unwritten");
        claims.GetProperty(Domain.Prompts.VoicePrompt.NothingIsNarrated.Id)
            .GetProperty("coverage").GetString().ShouldBe("unwritten");
    }

    [Fact]
    public void ALaterWrite_HandsTheResolverTheRouteAlreadyResolved()
    {
        // One paid lookup per run: the resolved route is kept, so every dispose after the first
        // presents a route whose provider is already known and the lookup short-circuits.
        var seen = new List<ServedRoute?>();

        _ledger.Record(EvalTier.Full, _first, new ScenarioResult(true, 3, 3, []));
        _ledger.Observe(new ServedRoute("m", null, "gen-1"));

        _ledger.WriteAll(_output, route =>
        {
            seen.Add(route);
            return Task.FromResult<ServedRoute?>(route! with { Provider = "Fireworks" });
        });
        _ledger.WriteAll(_output, route =>
        {
            seen.Add(route);
            return Task.FromResult(route);
        });

        seen[0]!.Provider.ShouldBeNull();
        seen[1]!.Provider.ShouldBe("Fireworks");
        Read("scorecard-full.json").GetProperty("provider").GetString().ShouldBe("Fireworks");
    }

    private static Scenario Synthetic(
        IReadOnlyList<string>? cites = null,
        IReadOnlyList<string>? guards = null,
        IReadOnlyList<string>? conditionals = null) => new()
        {
            Name = $"synthetic {Guid.NewGuid():N}",
            AgentId = "nabu",
            Turn = new EvalTurn { Text = "hola", Sender = "fran" },
            Instant = EvalInstant.Evening,
            CallCeiling = 1,
            Claims = cites ?? [],
            Guards = [.. (guards ?? []).Select(claim => new Guard(claim, "note"))],
            IfDelegated = conditionals is null
            ? []
            : [new ConditionalDelegation { Profile = "research", Claims = conditionals }],
            MayDelegateTo = conditionals is null ? [] : ["research"]
        };

    private static Task<ServedRoute?> Unresolved(ServedRoute? route) => Task.FromResult(route);

    private JsonElement Read(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(_output, file))).RootElement.Clone();
}