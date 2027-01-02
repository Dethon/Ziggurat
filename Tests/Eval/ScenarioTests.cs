using System.Reflection;
using Shouldly;
using Tests.Eval.Harness;
using Tests.Eval.Scenarios;

namespace Tests.Eval;

// The full tier: every scenario at the threshold it declares, leaving a per-claim scorecard
// behind. This is what a maintainer runs before and after a model bump, and the diff between two
// scorecards is what turns "behaviour got worse" into a number.
//
// One class per scenario family rather than one for the suite: xUnit runs a class's cases
// sequentially and parallelizes across classes, so the family classes are what lets ten scenarios
// be in flight at once — and each of those puts its own first wave of runs out together. Every class
// fronts the same scorecard ledger, every run leases a Redis database of its own, and
// EvalConcurrency bounds how many stacks the two kinds of parallelism can stand up at once.

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class TimerScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(TimerScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class AppScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(AppScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MailScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MailScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MailScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MailScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class ShellScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ShellScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class ShellScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ShellScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class VisualScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(VisualScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MechanismScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MechanismScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MechanismScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MechanismScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class VoiceScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(VoiceScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class VoiceScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(VoiceScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class HouseholdVoiceScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(HouseholdVoiceScenarios.All, 0, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class HouseholdVoiceScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(HouseholdVoiceScenarios.All, 1, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class HouseholdVoiceScenarioTests3(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(HouseholdVoiceScenarios.All, 2, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class HomeAssistantScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(HomeAssistantScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class HomeAssistantScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(HomeAssistantScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

// Ten scenarios, split in two like the Home Assistant family they belong beside.
[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WatchScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WatchScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WatchScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WatchScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

// A person's glucose watches, beside the home's, written and spoken: two classes of four.
[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class GlucoseWatchScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(GlucoseWatchScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class GlucoseWatchScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(GlucoseWatchScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class VaultScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(VaultScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class VaultScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(VaultScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MountScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MountScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class DelegationScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(DelegationScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MemoryScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MemoryScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MusicScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(MusicScenarios.All);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WebScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WebScenarios.All, 0, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WebScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WebScenarios.All, 1, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WebScenarioTests3(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WebScenarios.All, 2, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WebInteractionScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WebInteractionScenarios.All, 0, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WebInteractionScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WebInteractionScenarios.All, 1, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class WebInteractionScenarioTests3(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(WebInteractionScenarios.All, 2, of: 3);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class SugaryScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(SugaryScenarios.All, 0, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class SugaryScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(SugaryScenarios.All, 1, of: 2);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

// The Sugary tier's half that is scenarios: the sugary agent's own, again, on the model the pass
// names and filed under it beside the benchmark meals (Tests/Eval/Sugary/SugaryBenchmarkEvalTests).
[Trait("Category", "Eval")]
[Trait("Tier", "Sugary")]
public class SugaryTierScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(EvalTier.Sugary);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_OnTheNamedModel_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Sugary, scenario => scenario.Policy, scorecard);
}

// The research tier: the graded family, by name and never as part of a full pass. Run once per
// model — `ZIGGURAT_EVAL_MODEL=<id>` — and each pass leaves a scorecard filed under the model that
// served it, so two of them are a comparison.
[Trait("Category", "Eval")]
[Trait("Tier", "Research")]
public class ResearchScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ResearchScenarios.All, 0, of: 5);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task ARung_OverEveryRunItDeclares_IsMarked(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Research, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Research")]
public class ResearchScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ResearchScenarios.All, 1, of: 5);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task ARung_OverEveryRunItDeclares_IsMarked(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Research, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Research")]
public class ResearchScenarioTests3(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ResearchScenarios.All, 2, of: 5);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task ARung_OverEveryRunItDeclares_IsMarked(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Research, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Research")]
public class ResearchScenarioTests4(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ResearchScenarios.All, 3, of: 5);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task ARung_OverEveryRunItDeclares_IsMarked(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Research, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Research")]
public class ResearchScenarioTests5(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(ResearchScenarios.All, 4, of: 5);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task ARung_OverEveryRunItDeclares_IsMarked(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Research, scenario => scenario.Policy, scorecard);
}

// The seam the split opened: a family added to EvalSuite.All without a class here would report
// its claims as covered while nothing executes them, and a scenario wired into two classes would
// be recorded twice. Deterministic, so a bare run catches both before any money is spent.
public class ScenarioWiringTests
{
    // What one class may hold. A class is a collection and a collection is serial, so its
    // scenarios are a chain the rest of the pass ends up waiting on — the pass is only as short
    // as its longest class, however wide the run gate is opened.
    private const int ShardCeiling = 6;

    [Fact]
    public void EveryScenario_IsWiredIntoExactlyOneFullTierClass()
    {
        // The model checks (Tests/Eval/ModelChecks) run on a full pass too, and hold no scenarios.
        var wired = Classes("Tier", "Full").Where(HoldsScenarios).SelectMany(Named).ToList();

        wired.ShouldBe(
            EvalSuite.All.Where(s => s.Tier != EvalTier.Research).Select(s => s.Name).ToList(),
            ignoreOrder: true);
    }

    // The research family is the one the full tier leaves out, so it needs classes of its own
    // or nothing runs it at all — and a research scenario in a full-tier class would put its
    // bill on every routine pass.
    [Fact]
    public void EveryResearchScenario_IsWiredIntoExactlyOneResearchTierClass()
    {
        var wired = Classes("Tier", "Research").SelectMany(Named).ToList();

        wired.ShouldBe(ResearchScenarios.All.Select(s => s.Name).ToList(), ignoreOrder: true);
        ResearchScenarios.All.ShouldAllBe(s => s.Tier == EvalTier.Research);
        EvalSuite.All.Where(s => s.Tier == EvalTier.Research).Select(s => s.Name)
            .ShouldBe(ResearchScenarios.All.Select(s => s.Name), ignoreOrder: true);
    }

    // The sugary agent's scenarios guard its prompt in every full pass and run again in the Sugary
    // tier on the model that tier is scoring — every one of them, and nobody else's.
    [Fact]
    public void EverySugaryAgentScenario_IsWiredIntoTheSugaryTier()
    {
        var wired = Classes("Tier", "Sugary").Where(HoldsScenarios).SelectMany(Named).ToList();

        wired.ShouldBe(
            EvalSuite.All.Where(s => s.AgentId == Sugary.SugaryBenchmark.Agent).Select(s => s.Name).ToList(),
            ignoreOrder: true);
        wired.ShouldNotBeEmpty();
    }

    private static bool HoldsScenarios(Type type) =>
        type.GetProperty("Scenarios", BindingFlags.Public | BindingFlags.Static) is not null;

    [Fact]
    public void NoScenarioClass_HoldsMoreThanTheShardCeiling()
    {
        // The changed tier is exempt: its rows are whatever the diff selected, on a pass whose
        // point is the bill rather than the wall clock.
        // So is the Sugary tier's benchmark, which is meals rather than scenarios and runs them
        // together under the run gate rather than as a class's serial rows.
        var longest = Classes("Category", "Eval")
            .Except(Classes("Tier", "Changed"))
            .Where(HoldsScenarios)
            .Select(type => (Class: type.Name, Count: Named(type).Count()))
            .Where(held => held.Count > ShardCeiling)
            .ToList();

        // A family that outgrows the ceiling takes another shard, not a longer chain.
        longest.ShouldBeEmpty(
            $"these classes are longer than {ShardCeiling} scenarios: "
            + string.Join(", ", longest.Select(held => $"{held.Class} ({held.Count})")));
    }

    private static IEnumerable<Type> Classes(string trait, string value) =>
        typeof(ScenarioWiringTests).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && type.CustomAttributes.Any(attribute =>
                attribute.AttributeType == typeof(TraitAttribute)
                && Equals(attribute.ConstructorArguments[0].Value, trait)
                && Equals(attribute.ConstructorArguments[1].Value, value)));

    private static IEnumerable<string> Named(Type type) =>
        ((IEnumerable<object[]>)type
            .GetProperty("Scenarios", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!)
            .Select(row => (string)row[0]);
}

// Two agents' questions, in four classes: they are short, and one class would run them one after another.
[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class LookupScenarioTests(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(LookupScenarios.All, 0, of: 4);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class LookupScenarioTests2(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(LookupScenarios.All, 1, of: 4);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class LookupScenarioTests3(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(LookupScenarios.All, 2, of: 4);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class LookupScenarioTests4(EvalScorecard scorecard) : IClassFixture<EvalScorecard>
{
    public static TheoryData<string> Scenarios => EvalSuite.Named(LookupScenarios.All, 3, of: 4);

    [SkippableTheory]
    [MemberData(nameof(Scenarios))]
    public Task AScenario_AtItsDeclaredThreshold_Holds(string name) =>
        EvalSuite.AssertAsync(name, EvalTier.Full, scenario => scenario.Policy, scorecard);
}