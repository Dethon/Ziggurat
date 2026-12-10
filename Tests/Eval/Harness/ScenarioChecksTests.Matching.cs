using Infrastructure.Agents.ChatClients;
using Shouldly;

namespace Tests.Eval.Harness;

// Matching a recorded call to what a scenario names: by path, mount, tool-name pattern and manual.
public partial class ScenarioChecksTests
{
    // The registry resolves "ha/setup-index.md" at /ha, so the matcher must too.
    [Fact]
    public void AMountPathMissingItsSlash_IsMatchedAsThatMount()
    {
        var scenario = Timer() with
        {
            Required =
            [
                new CallExpectation { Label = "index", Tool = Read, Arguments = [Arg.Path("/ha/setup-index.md")] }
            ]
        };
        var recording = new Recording();
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 0, ToolName = Read, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"filePath":"ha/setup-index.md"}""", Result = "{}"
        });

        ScenarioChecks.Failures(scenario, recording)
            .ShouldNotContain(f => f.Contains("never happened") || f.Contains("unnecessary"));
    }

    [Fact]
    public async Task ACallNamingItsPathSomethingElse_IsStillMatchedByPath()
    {
        // Create and read say `filePath`, remove and info `path`, glob `basePath`: one spelling
        // known would tolerate a write anywhere under another.
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            new ScriptedTurn.Step(Create, new Dictionary<string, object?>
            {
                ["filePath"] = "/schedules/pasta/task.json"
            }));

        var scenario = Timer() with { Permitted = [new CallPermission(Create, "/timers*")] };

        ScenarioChecks.Failures(scenario, recording).ShouldContain(f => f.Contains("unnecessary"));
    }

    // An exec that names no directory runs in the sandbox's workspace and says so in its result's
    // cwd, so it is permitted where that directory is, whatever mount its command reads.
    [Theory]
    [InlineData("/sandbox*", false)]
    [InlineData("/vault*", true)]
    public async Task AnExecNamingNoDirectory_IsMatchedWhereItRan(string permitted, bool unnecessary)
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            new ScriptedTurn.Step(Exec, new Dictionary<string, object?>
            {
                ["command"] = "ls -R /vault/Cocina"
            }, """{"exitCode":0,"stdout":"","cwd":"/sandbox/workspace"}"""),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with { Permitted = [new CallPermission(Exec, permitted)] };

        ScenarioChecks.Failures(scenario, recording).Any(f => f.Contains("unnecessary")).ShouldBe(unnecessary);
    }

    [Fact]
    public async Task ReadingAnActionsManual_IsPermittedWithoutPermittingTheAction()
    {
        // An action's manual is an exec with --help; permitting exec on the directory to allow it
        // would permit every action there, the forbidden one included.
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Exec("/ha/entities/media_player/altavoz", "./media_seek --help"),
            ScriptedTurn.Exec("/ha/entities/media_player/altavoz", "./media_seek --seek_position 1"));

        var scenario = Seeking();

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnActionRunForRealUnderTheSamePermission_IsStillUnnecessary()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Exec("/ha/entities/media_player/altavoz", "./media_seek --seek_position 1"),
            ScriptedTurn.Exec("/ha/entities/media_player/altavoz", "./music_assistant.play_media --media_id x"));

        ScenarioChecks.Failures(Seeking(), recording)
            .ShouldHaveSingleItem().ShouldContain("play_media");
    }

    private static Scenario Seeking() => new()
    {
        Name = "start it over",
        AgentId = "nabu",
        Turn = new EvalTurn { Text = "ponlo desde el principio", Sender = "jack" },
        Instant = new DateTimeOffset(2026, 8, 18, 20, 0, 0, TimeSpan.FromHours(2)),
        CallCeiling = 4,
        Required =
        [
            new CallExpectation
            {
                Label = "seek",
                Tool = Exec,
                Arguments = [Arg.Matches("command", @"^(\./)?media_seek(\s|$)")]
            }
        ],
        Permitted = [CallPermission.Manual(Exec, "/ha*")]
    };

    [Fact]
    public async Task ARequiredCallNamedByPattern_MatchesTheServerThatActuallyAnswered()
    {
        // An MCP tool is named after the host and port it was dialled on, and the port is whatever was free.
        var recording = await ScriptedTurn.RunAsync(
            "listo", ScriptedTurn.Call("mcp__localhost-49812__web_search"));

        ScenarioChecks.Failures(Searching(), recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task APatternThatMatchesNothingCalled_StillFails()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo", ScriptedTurn.Call("mcp__localhost-49812__web_browse"));

        ScenarioChecks.Failures(Searching(), recording)
            .ShouldContain(f => f.Contains("never happened"));
    }

    private static Scenario Searching() => new()
    {
        Name = "search before browsing",
        AgentId = "jonas",
        Turn = new EvalTurn { Text = "busca la receta", Sender = "jack" },
        Instant = new DateTimeOffset(2026, 8, 18, 20, 0, 0, TimeSpan.FromHours(2)),
        CallCeiling = 3,
        Required = [new CallExpectation { Label = "search", Tool = "mcp__*__web_search" }],
        Permitted = [new CallPermission("mcp__*__web_browse")]
    };
}