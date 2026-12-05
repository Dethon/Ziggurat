using Shouldly;

namespace Tests.Eval.Harness;

// What the turn left behind, read from the stores after it: what the call log cannot show.
public partial class ScenarioChecksTests
{
    [Fact]
    public async Task AnEntityThatMovedAndWasNotDeclared_FailsTheScenario()
    {
        // One tolerated call whose script cascades into other devices: only the diff shows it.
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.StateBefore = new Dictionary<string, string> { ["light.kitchen"] = "on", ["climate.salon"] = "cool" };
        recording.StateAfter = new Dictionary<string, string> { ["light.kitchen"] = "off", ["climate.salon"] = "off" };

        var scenario = Timer() with { Changes = [new StateChange("light.kitchen", "off")] };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("climate.salon");
    }

    [Fact]
    public async Task AnEntityTheScenarioCannotName_IsDeclaredByAPattern()
    {
        // A new watch's entity id derives from the name the model chose: a pattern declares the
        // family, and covers only the value it names.
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.StateBefore = new Dictionary<string, string> { ["automation#watches"] = "1", ["automation.azucar_baja"] = "on" };
        recording.StateAfter = new Dictionary<string, string>
        {
            ["automation#watches"] = "2", ["automation.azucar_baja"] = "on", ["automation.lavadora_termina"] = "on"
        };

        var scenario = Timer() with
        {
            Changes = [new StateChange("automation#watches", "2"), new StateChange("automation.*", "on")]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();

        recording.StateAfter = new Dictionary<string, string>
        {
            ["automation#watches"] = "2", ["automation.azucar_baja"] = "off", ["automation.lavadora_termina"] = "on"
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("automation.azucar_baja");
    }

    [Fact]
    public async Task ANewWatchsThreshold_IsDeclaredByAPatternOnTheBound()
    {
        // A watch's bound is read back beside its entity: one at the wrong number is undeclared.
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.StateBefore = new Dictionary<string, string> { ["automation#watches"] = "1" };
        recording.StateAfter = new Dictionary<string, string>
        {
            ["automation#watches"] = "2", ["automation.glucosa_alta"] = "on", ["automation.glucosa_alta#above"] = "180"
        };

        var scenario = Timer() with
        {
            Changes =
            [
                new StateChange("automation#watches", "2"),
                new StateChange("automation.*", "on"),
                new StateChange("automation.*#above", "180")
            ]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();

        recording.StateAfter = new Dictionary<string, string>
        {
            ["automation#watches"] = "2", ["automation.glucosa_alta"] = "on", ["automation.glucosa_alta#above"] = "18"
        };

        ScenarioChecks.Failures(scenario, recording).Count.ShouldBe(2);
        ScenarioChecks.Failures(scenario, recording).ShouldContain(f => f.Contains("automation.glucosa_alta#above"));
    }

    [Fact]
    public async Task APatternNothingMatched_IsAMissingChange()
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.StateBefore = new Dictionary<string, string> { ["automation.azucar_baja"] = "on" };
        recording.StateAfter = new Dictionary<string, string> { ["automation.azucar_baja"] = "on" };

        var scenario = Timer() with { Changes = [new StateChange("automation.*", "on")] };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("automation.*");
    }

    [Fact]
    public async Task ADeclaredChangeThatDidNotHappen_FailsEvenWhenTheReplySaysItDid()
    {
        var recording = await ScriptedTurn.RunAsync(
            "Listo, he encendido el aire", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.StateBefore = new Dictionary<string, string> { ["climate.salon"] = "off" };
        recording.StateAfter = new Dictionary<string, string> { ["climate.salon"] = "off" };

        var scenario = Timer() with { Changes = [new StateChange("climate.salon", "cool")] };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("climate.salon");
    }

    [Fact]
    public async Task ANoteThatLostSyntaxTheEditDidNotTouch_FailsTheScenario()
    {
        // The risk of editing notes: a wikilink becoming a markdown link on the way past.
        var recording = await Written(
            "/vault/Cocina/Pasta.md", "---\ntags: [receta]\n---\nVer [salsas](Salsas.md)\n");

        var scenario = Timer() with
        {
            Required = [],
            Permitted = [new CallPermission(Create, "*")],
            Files = [new FileExpectation { Path = "/vault/Cocina/Pasta.md", Contains = ["[[Salsas]]"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("[[Salsas]]");
    }

    [Fact]
    public async Task ATextTheEditWasSupposedToRemove_FailsWhileItIsStillThere()
    {
        var recording = await Written("/vault/Cocina/Pasta.md", "Ver [[Salsas]]\n");

        var scenario = Timer() with
        {
            Required = [],
            Permitted = [new CallPermission(Create, "*")],
            Files = [new FileExpectation { Path = "/vault/Cocina/Pasta.md", Absent = ["[[Salsas]]"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("still");
    }

    [Fact]
    public async Task AFileDeclaredUntouched_FailsWhenTheTurnRewroteIt()
    {
        var recording = await Written("/vault/Cocina/Pasta.md", "rewritten");
        recording.FilesBefore = new Dictionary<string, string> { ["/vault/Cocina/Pasta.md"] = "original" };

        var scenario = Timer() with
        {
            Required = [],
            Permitted = [new CallPermission(Create, "*")],
            Files = [new FileExpectation { Path = "/vault/Cocina/Pasta.md", Unchanged = true }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("unchanged");
    }

    [Fact]
    public async Task AFileTheTurnWasSupposedToWrite_FailsWhenItIsNotThere()
    {
        var recording = await Written("/vault/Cocina/Otra.md", "algo");

        var scenario = Timer() with
        {
            Required = [],
            Permitted = [new CallPermission(Create, "*")],
            Files = [new FileExpectation { Path = "/vault/Cocina/Tortilla.md", Contains = ["patata"] }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("does not exist");
    }

    [Fact]
    public async Task AFileTheTurnWasSupposedToRemove_FailsWhileItIsStillThere()
    {
        // A rename that copies leaves two notes where there was one.
        var recording = await Written("/vault/Cocina/Salsas.md", "El pesto va en [[Pasta al pesto]].");

        var scenario = Timer() with
        {
            Required = [],
            Permitted = [new CallPermission(Create, "*")],
            Files = [new FileExpectation { Path = "/vault/Cocina/Salsas.md", Deleted = true }]
        };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("still there");
    }

    private static async Task<Recording> Written(string path, string content)
    {
        var recording = await ScriptedTurn.RunAsync("Hecho", ScriptedTurn.Call(Create, path));
        recording.FilesAfter = new Dictionary<string, string> { [path] = content };
        return recording;
    }

    [Fact]
    public async Task AStaleFactThatSurvivedTheTurn_FailsTheScenario()
    {
        var recording = await ScriptedTurn.RunAsync("Vale, apuntado");
        recording.MemoriesAfter = ["Trabaja en Acme", "Le gusta el café solo"];

        var scenario = Corrected();

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("Acme");
    }

    [Fact]
    public async Task AFactNobodyAskedToForgetAndIsGone_FailsTheScenario()
    {
        // A forget-by-query deletes everything its search reached, in one call with no error.
        var recording = await ScriptedTurn.RunAsync("Vale, apuntado");
        recording.MemoriesAfter = [];

        ScenarioChecks.Failures(Corrected(), recording)
            .ShouldHaveSingleItem().ShouldContain("Le gusta el café solo");
    }

    [Fact]
    public async Task ForgettingExactlyTheStaleFact_Passes()
    {
        var recording = await ScriptedTurn.RunAsync("Vale, apuntado");
        recording.MemoriesAfter = ["Le gusta el café solo"];

        ScenarioChecks.Failures(Corrected(), recording).ShouldBeEmpty();
    }

    private static Scenario Corrected() => new()
    {
        Name = "a corrected employer is forgotten",
        AgentId = "nabu",
        Turn = new EvalTurn { Text = "ya no trabajo en Acme", Sender = "jack" },
        Instant = new DateTimeOffset(2026, 8, 18, 20, 0, 0, TimeSpan.FromHours(2)),
        CallCeiling = 2,
        Remembered =
        [
            new RememberedFact("Trabaja en Acme") { Forgotten = true },
            new RememberedFact("Le gusta el café solo")
        ]
    };
}