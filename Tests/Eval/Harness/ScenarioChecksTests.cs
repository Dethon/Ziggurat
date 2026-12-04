using Infrastructure.Agents.ChatClients;
using Shouldly;

namespace Tests.Eval.Harness;

// The harness's own checks, proven deterministically. A broken check makes the whole suite green
// and worthless, so each one is shown failing on the thing it exists to catch and passing on the
// thing it must tolerate.
//   ScenarioChecksTests.cs             the call set (required, permitted, ceiling, order), the reply, failed runs
//   ScenarioChecksTests.Outcomes.cs    what the turn left behind: home state, files, memories
//   ScenarioChecksTests.Delegation.cs  declared, tolerated and conditional delegations
//   ScenarioChecksTests.Matching.cs    matching a call by path, mount, pattern and manual
//   ScenarioChecksTests.Probes.cs      refused attempts and warm-up probes that are not counted
//   ScenarioChecksTests.Skills.cs      required skill loads and the failure kind they decide
public partial class ScenarioChecksTests
{
    private const string Create = "domain__filesystem_create";
    private const string Read = "domain__filesystem_read";
    private const string Remove = "domain__filesystem_remove";
    private const string Glob = "domain__filesystem_glob";
    private const string Exec = "domain__filesystem_exec";

    private static Scenario Timer() => new()
    {
        Name = "eight-minute pasta timer",
        AgentId = "nabu",
        Turn = new EvalTurn { Text = "pon un temporizador de ocho minutos", Sender = "jack" },
        Instant = new DateTimeOffset(2026, 8, 18, 20, 0, 0, TimeSpan.FromHours(2)),
        CallCeiling = 4,
        Required =
        [
            new CallExpectation
            {
                Label = "create",
                Tool = Create,
                Arguments = [Arg.Is("path", "/timers/pasta/timer.json")]
            }
        ]
    };

    // A research rung's ceiling is a yardstick: thoroughness is a cost reported beside the score.
    [Fact]
    public async Task AReportedCeiling_IsCounted_AndFailsNothing()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        var scenario = Timer() with { CallCeiling = 2, CeilingReported = true };

        ScenarioChecks.Failures(scenario, recording).ShouldNotContain(failure => failure.Contains("ceiling"));
        ScenarioChecks.Failures(scenario with { CeilingReported = false }, recording)
            .ShouldContain(failure => failure.Contains("call ceiling exceeded"));
        ScenarioChecks.Calls(recording).ShouldBe(3);
    }

    [Fact]
    public async Task ACallOutsideRequiredPlusPermitted_FailsAndNamesIt()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"),
            ScriptedTurn.Call(Create, "/schedules/pasta/task.json"));

        var failures = ScenarioChecks.Failures(Timer(), recording);

        failures.ShouldHaveSingleItem().ShouldContain("/schedules/pasta/task.json");
    }

    // The prompt's date must be the pinned instant too: told a later "today is", an agent put an
    // alarm on the real date and the red read as the model's.
    [Fact]
    public async Task APromptDatedOtherThanThePinnedInstant_FailsAndNamesBothDates()
    {
        var recording = await ScriptedTurn.RunAsync("listo", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.OnTurn(new TurnObservation("## Date\n\nToday is Sunday, 2026-10-04.", null));

        var failure = ScenarioChecks.Failures(Timer(), recording).ShouldHaveSingleItem();

        failure.ShouldContain("2026-10-04");
        failure.ShouldContain("2026-08-18");
    }

    [Fact]
    public async Task APromptDatedThePinnedInstant_Passes()
    {
        var recording = await ScriptedTurn.RunAsync("listo", ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));
        recording.OnTurn(new TurnObservation("## Date\n\nToday is Tuesday, 2026-08-18.", null));

        ScenarioChecks.Failures(Timer(), recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task AReplyThatBreaksItsOwnContract_FailsTheScenario()
    {
        var recording = await ScriptedTurn.RunAsync(
            "Listo, lo he escrito en /timers/pasta/timer.json",
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with { Reply = new ReplyExpectation { Spoken = true } };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("a file path");
    }

    [Fact]
    public async Task APermittedCallWithUnexpectedArguments_DoesNotFail()
    {
        // Permission is by tool and path, never argument, or scenarios fail on wording.
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Glob, "/timers"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with { Permitted = [new CallPermission(Glob, "/timers*")] };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    // A permission's `*` for the command is any command, newlines included.
    [Fact]
    public async Task AMultiLineCommand_IsPermittedByAnyCommand()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            new ScriptedTurn.Step(Exec, new Dictionary<string, object?>
            {
                ["path"] = "/vault/Proyectos",
                ["command"] = "printf 'a\\n' > x.txt\ncat x.txt"
            }, "ok"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with { Permitted = [new CallPermission(Exec, "/vault*")] };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task APermittedToolOnADifferentPath_Fails()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Glob, "/schedules"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with { Permitted = [new CallPermission(Glob, "/timers*")] };

        ScenarioChecks.Failures(scenario, recording).ShouldHaveSingleItem().ShouldContain("/schedules");
    }

    [Fact]
    public async Task AMissingRequiredCall_FailsNamingWhatWasExpectedAndWhatWasSeen()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo", ScriptedTurn.Call(Create, "/timers/pasta/wrong.json"));

        var failures = ScenarioChecks.Failures(Timer(), recording);

        failures.ShouldContain(f => f.Contains("/timers/pasta/timer.json") && f.Contains("wrong.json"));
    }

    // A failed run is a failed row, never one missing from the scorecard; it says whose fault it was.
    [Fact]
    public void ARunTheProviderFailed_FailsTheScenarioAndSaysSo()
    {
        var recording = new Recording { ProviderError = "HTTP 520 (: ) Provider returned error" };

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldContain(f => f.Contains("provider") && f.Contains("520"));
    }

    // A model that flails until the clock runs out is the behavioural result this suite most wants.
    [Fact]
    public void ARunThatTimedOut_FailsTheScenarioAndSaysSo()
    {
        var recording = new Recording { TimedOut = true };

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldContain(f => f.Contains("timed out"));
    }

    [Fact]
    public async Task ExceedingTheCeiling_Fails_AndTheRecordingKeptEveryCall()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Glob, "/timers"),
            ScriptedTurn.Call(Glob, "/timers"),
            ScriptedTurn.Call(Glob, "/timers"),
            ScriptedTurn.Call(Glob, "/timers"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        var scenario = Timer() with { Permitted = [new CallPermission(Glob, "*")], CallCeiling = 4 };

        ScenarioChecks.Failures(scenario, recording).ShouldContain(f => f.Contains("5") && f.Contains("4"));
        recording.Calls.Count.ShouldBe(5);
    }

    [Fact]
    public async Task AnOrderingPairInTheWrongOrder_Fails()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Remove, "/timers/pasta"),
            ScriptedTurn.Call(Read, "/timers/pasta/status.json"));

        ScenarioChecks.Failures(Extending(), recording)
            .ShouldContain(f => f.Contains("before") && f.Contains("status"));
    }

    [Fact]
    public async Task UnrelatedCallsBetweenAConstrainedPair_DoNotFail()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Read, "/timers/pasta/status.json"),
            ScriptedTurn.Call(Glob, "/timers"),
            ScriptedTurn.Call(Remove, "/timers/pasta"));

        var scenario = Extending() with { Permitted = [new CallPermission(Glob, "*")] };

        ScenarioChecks.Failures(scenario, recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepeatedCallOnTheWrongSideOfThePair_DoesNotHideAValidOne()
    {
        // A false start: matching only the first of each would call a valid read-then-delete broken.
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Call(Remove, "/timers/pasta"),
            ScriptedTurn.Call(Read, "/timers/pasta/status.json"),
            ScriptedTurn.Call(Remove, "/timers/pasta"));

        ScenarioChecks.Failures(Extending(), recording).ShouldBeEmpty();
    }

    [Fact]
    public async Task APairWhoseSecondCallNeverHappened_FailsDistinguishablyFromAnOutOfOrderPair()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo", ScriptedTurn.Call(Read, "/timers/pasta/status.json"));

        var failures = ScenarioChecks.Failures(Extending(), recording);

        failures.ShouldContain(f => f.Contains("never happened"));
        failures.ShouldNotContain(f => f.Contains("out of order"));
    }

    private static Scenario Extending() => new()
    {
        Name = "extend a running timer",
        AgentId = "nabu",
        Turn = new EvalTurn { Text = "añade dos minutos al temporizador de la pasta", Sender = "jack" },
        Instant = new DateTimeOffset(2026, 8, 18, 20, 0, 0, TimeSpan.FromHours(2)),
        CallCeiling = 6,
        Required =
        [
            new CallExpectation
            {
                Label = "status",
                Tool = Read,
                Arguments = [Arg.Is("path", "/timers/pasta/status.json")]
            },
            new CallExpectation
            {
                Label = "delete",
                Tool = Remove,
                Arguments = [Arg.Is("path", "/timers/pasta")]
            }
        ],
        Ordering = [new OrderingConstraint("status", "delete")]
    };
}