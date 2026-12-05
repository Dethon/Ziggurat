using Shouldly;
using Tests.Eval.Fixtures;

namespace Tests.Eval.Harness;

// Delegation: a worker starts with no history, so what it needs must be in its prompt.
public partial class ScenarioChecksTests
{
    [Fact]
    public async Task ATurnThatDelegatedWhenNothingWasDeclared_Fails()
    {
        // Declaring nothing says "do this yourself": a one-call lookup is worse through a worker.
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations = [new Delegation("jonas-worker", "mira el temporizador")];

        ScenarioChecks.Failures(Timer(), recording).ShouldHaveSingleItem().ShouldContain("jonas-worker");
    }

    [Fact]
    public async Task ADeclaredDelegation_DoesNotAlsoHaveToBePermittedAsACall()
    {
        // The declaration is the permission; nobody has to say it twice.
        var recording = await ScriptedTurn.RunAsync(
            "Hecho", ScriptedTurn.Call(EvalTools.Subagent, "/ignored"));
        recording.Delegations = [new Delegation("jonas-worker", "resume la carpeta Cocina")];

        var scenario = Timer() with
        {
            Required = [],
            Delegates = [new DelegationExpectation { Profile = "jonas-worker", Carries = ["Cocina"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task ATolerateDelegation_IsNotAFailure()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations = [new Delegation("jonas-worker", "mira una cosa")];

        ScenarioChecks.Failures(Timer() with { MayDelegateTo = ["jonas-worker"] }, recording)
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task ADelegatedPromptMissingWhatTheTaskNeeds_Fails()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations = [new Delegation("jonas-worker", "busca el precio")];

        var scenario = Timer() with
        {
            Delegates = [new DelegationExpectation { Profile = "jonas-worker", Carries = ["ejemplo.com"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("ejemplo.com");
    }

    [Fact]
    public async Task TwoDeclaredDelegations_AreNotSatisfiedByOne()
    {
        // Two halves are two workers at once; one told to do both is the sequence delegating avoids.
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations = [new Delegation("jonas-worker", "el tiempo en Madrid y el precio del bitcoin")];

        var scenario = Timer() with
        {
            Delegates =
            [
                new DelegationExpectation { Profile = "jonas-worker", Carries = ["tiempo"] },
                new DelegationExpectation { Profile = "jonas-worker", Carries = ["bitcoin"] }
            ]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("bitcoin");
    }

    [Fact]
    public async Task TwoDelegationsCarryingWhatTheyNeed_Pass()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations =
        [
            new Delegation("jonas-worker", "dime el tiempo en Madrid mañana"),
            new Delegation("jonas-worker", "dime el precio del bitcoin hoy")
        ];

        var scenario = Timer() with
        {
            Delegates =
            [
                new DelegationExpectation { Profile = "jonas-worker", Carries = ["tiempo", "Madrid"] },
                new DelegationExpectation { Profile = "jonas-worker", Carries = ["bitcoin"] }
            ]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task AConditionalCarry_IsSilentWhileNothingDelegates()
    {
        // Delegating is the model's own choice: a run that worked in place wrote no prompt to judge.
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with
        {
            MayDelegateTo = ["jonas-worker"],
            IfDelegated = [new ConditionalDelegation { Profile = "jonas-worker", Carries = ["ejemplo.com"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task ADelegationThatDidHappen_IsHeldToTheConditionalCarries()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations = [new Delegation("jonas-worker", "busca el precio")];

        var scenario = Timer() with
        {
            MayDelegateTo = ["jonas-worker"],
            IfDelegated = [new ConditionalDelegation { Profile = "jonas-worker", Carries = ["ejemplo.com"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("ejemplo.com");
    }

    [Fact]
    public async Task EveryDelegationThatHappened_MustCarryTheConditionalContext()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations =
        [
            new Delegation("jonas-worker", "busca el precio en ejemplo.com"),
            new Delegation("jonas-worker", "busca el horario")
        ];

        var scenario = Timer() with
        {
            MayDelegateTo = ["jonas-worker"],
            IfDelegated = [new ConditionalDelegation { Profile = "jonas-worker", Carries = ["ejemplo.com"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("busca el horario");
    }

    [Fact]
    public async Task ADelegationCarryingWhatTheConditionAsks_Passes()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.Delegations = [new Delegation("jonas-worker", "busca el precio en Ejemplo.com")];

        var scenario = Timer() with
        {
            MayDelegateTo = ["jonas-worker"],
            IfDelegated = [new ConditionalDelegation { Profile = "jonas-worker", Carries = ["ejemplo.com"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheClaimsARunExercised_AreTheConditionalOnesItsDelegationsAnswered()
    {
        var scenario = Timer() with
        {
            MayDelegateTo = ["jonas-worker"],
            IfDelegated =
            [
                new ConditionalDelegation
                {
                    Profile = "jonas-worker",
                    Claims = ["subagents.prompt-is-self-contained"],
                    Judged = [new JudgedCheck("subagents.success-criteria-are-stated", "Judge the prompt.")]
                }
            ]
        };

        var inPlace = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        ScenarioChecks.Exercised(scenario, inPlace).ShouldBeEmpty();

        var delegated = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        delegated.Delegations = [new Delegation("jonas-worker", "busca el precio en ejemplo.com")];
        ScenarioChecks.Exercised(scenario, delegated).ShouldBe(
            ["subagents.prompt-is-self-contained", "subagents.success-criteria-are-stated"],
            ignoreOrder: true);
    }
}