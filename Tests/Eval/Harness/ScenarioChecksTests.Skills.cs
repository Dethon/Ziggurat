using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Skills;
using Shouldly;

namespace Tests.Eval.Harness;

public partial class ScenarioChecksTests
{
    // A scenario requiring a load fails one of two ways, and the kind says which half of the skill
    // to edit: a load that never happened is the description's red, a rule ignored after it the body's.
    [Fact]
    public async Task ARequiredLoadThatNeverHappened_IsASkillNotLoadedFailure()
    {
        var recording = await ScriptedTurn.RunAsync("listo", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        var scenario = RequiringTheLoad();

        var failures = ScenarioChecks.Failures(scenario, recording);

        failures.ShouldContain(f => f.Contains("required call 'skill' never happened"));
        ScenarioChecks.KindOf(scenario, recording, failures).ShouldBe(FailureKind.SkillNotLoaded);
    }

    [Fact]
    public async Task ALoadThatHappened_AndACheckThatFailed_IsARuleIgnoredFailure()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Load("home-watches"),
            ScriptedTurn.Call(Create, "/timers/wrong/timer.json"));
        var scenario = RequiringTheLoad();

        var failures = ScenarioChecks.Failures(scenario, recording);

        failures.ShouldNotContain(f => f.Contains("required call 'skill'"));
        failures.ShouldContain(f => f.Contains("required call 'create' never happened"));
        ScenarioChecks.KindOf(scenario, recording, failures).ShouldBe(FailureKind.RuleIgnored);
    }

    [Fact]
    public async Task ALoadOfAnotherSkill_IsStillASkillNotLoadedFailure()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Load("vault"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        var scenario = RequiringTheLoad();

        var failures = ScenarioChecks.Failures(scenario, recording);

        ScenarioChecks.KindOf(scenario, recording, failures).ShouldBe(FailureKind.SkillNotLoaded);
    }

    // A turn the provider refused never reached the model: no evidence about any prose.
    [Fact]
    public async Task ATurnTheProviderRefused_IsNeitherTheDescriptionsFaultNorTheBodys()
    {
        var recording = await ScriptedTurn.RunAsync("");
        recording.ProviderError = "520 upstream error";
        var scenario = RequiringTheLoad();

        var failures = ScenarioChecks.Failures(scenario, recording);

        ScenarioChecks.KindOf(scenario, recording, failures).ShouldBe(FailureKind.RunFailed);
    }

    // Told two different days, whichever the model believed says nothing about the prose.
    [Fact]
    public async Task APromptDatedOffThePinnedInstant_IsARunFailedNotARuleIgnored()
    {
        var recording = await ScriptedTurn.RunAsync("listo", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.OnTurn(new TurnObservation("Today is Sunday, 2026-10-04.", null));

        var failures = ScenarioChecks.Failures(Timer(), recording);

        ScenarioChecks.KindOf(Timer(), recording, failures).ShouldBe(FailureKind.RunFailed);
    }

    [Fact]
    public async Task AScenarioRequiringNoLoad_FailsAsARuleIgnored_AndPassesWithNoKind()
    {
        var red = await ScriptedTurn.RunAsync("listo", ScriptedTurn.Call(Create, "/timers/wrong/timer.json"));
        var green = await ScriptedTurn.RunAsync("listo", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        ScenarioChecks.KindOf(Timer(), red, ScenarioChecks.Failures(Timer(), red)).ShouldBe(FailureKind.RuleIgnored);
        ScenarioChecks.KindOf(Timer(), green, ScenarioChecks.Failures(Timer(), green)).ShouldBeNull();
    }

    // A load is an ordinary call: unrequired and unpermitted, it is unnecessary.
    [Fact]
    public async Task ALoadNoScenarioAskedFor_IsAnUnnecessaryCall()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Load("home-watches"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var failures = ScenarioChecks.Failures(Timer(), recording);

        failures.ShouldHaveSingleItem().ShouldContain($"unnecessary call: {EvalTools.LoadSkill}");
    }

    [Fact]
    public async Task APermissionNamingASkill_ToleratesThatLoad_AndNoOther()
    {
        var scenario = Timer() with { Permitted = [.. Timer().Permitted, CallPermission.Load("home-assistant")] };
        var named = await ScriptedTurn.RunAsync(
            "listo", ScriptedTurn.Load("home-assistant"), ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        var other = await ScriptedTurn.RunAsync(
            "listo", ScriptedTurn.Load("home-watches"), ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        ScenarioChecks.Failures(scenario, named).ShouldBeEmpty();
        ScenarioChecks.Failures(scenario, other).ShouldHaveSingleItem().ShouldContain("unnecessary call");
    }

    private static Scenario RequiringTheLoad() => Timer() with
    {
        Required =
        [
            new CallExpectation
            {
                Label = "skill",
                Tool = EvalTools.LoadSkill,
                Arguments = [Arg.Is(SkillsProvider.SkillNameParameter, "home-watches")]
            },
            .. Timer().Required
        ]
    };
}