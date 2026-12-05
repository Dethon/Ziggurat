using Infrastructure.Agents.ChatClients;
using Shouldly;

namespace Tests.Eval.Harness;

// Calls not counted against a scenario: a refused attempt corrected into the required call, and the
// warm-up probe some models open a turn with. The ceiling still counts a refused attempt.
public partial class ScenarioChecksTests
{
    // A refusal that names the fix is the tool working: same tool, same path, nothing written.
    [Fact]
    public void ARefusedAttemptAtTheRequiredCall_CorrectedIntoIt_IsNotUnnecessary()
    {
        var recording = new Recording();
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 0, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/timers/pasta/timer.json","content":"{\"target\":{\"satellite\":\"x\"}}"}""",
            Result = """{"ok":false,"errorCode":"invalid_argument","message":"target is required"}"""
        });
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 1, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/timers/pasta/timer.json","content":"{\"target\":{\"room\":\"kitchen\"}}"}""",
            Result = """{"status":"created"}"""
        });

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldNotContain(f => f.Contains("unnecessary call"));
    }

    // The warm-up tic's browse shape: a placeholder page for one character.
    [Fact]
    public void ABrowseOfAPlaceholderForOneCharacter_IsAWarmUpProbe()
    {
        var recording = new Recording();
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 0, ToolName = "mcp__localhost-1__web_browse", Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"url":"https://example.com","maxLength":1}""", Result = "{}"
        });
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 1, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/timers/pasta/timer.json","content":"{}"}""", Result = "{}"
        });

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldNotContain(f => f.Contains("unnecessary"));
    }

    // The fix a refusal names can be the file's name: same tool, same directory.
    [Fact]
    public void ARefusedAttemptAtTheWrongFileName_CorrectedInTheSameDirectory_IsNotUnnecessary()
    {
        var recording = new Recording();
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 0, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/timers/pasta/pasta.json","content":"{\"durationSeconds\":480}"}""",
            Result = """{"ok":false,"errorCode":"invalid_argument","message":"Create a timer at /<timerId>/timer.json (got 'pasta/pasta.json')"}"""
        });
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 1, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/timers/pasta/timer.json","content":"{\"durationSeconds\":480}"}""",
            Result = """{"status":"created"}"""
        });

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldNotContain(f => f.Contains("unnecessary call"));
    }

    // A refusal on another mount is no step towards the required call.
    [Fact]
    public void ARefusedAttemptElsewhere_BeforeTheRequiredCall_IsStillUnnecessary()
    {
        var recording = new Recording();
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 0, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/schedules/nabu/pasta/schedule.json","content":"{}"}""",
            Result = """{"ok":false,"errorCode":"invalid_argument","message":"prompt is required"}"""
        });
        recording.OnInvoked(new ToolInvocation
        {
            Sequence = 1, ToolName = Create, Outcome = ToolInvocationOutcome.Completed,
            Arguments = """{"path":"/timers/pasta/timer.json","content":"{\"durationSeconds\":480}"}""",
            Result = """{"status":"created"}"""
        });

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldContain(f => f.Contains("unnecessary call") && f.Contains("/schedules/"));
    }

    [Fact]
    public async Task AWarmUpProbeThatAsksNothing_IsNotCountedAgainstTheScenario()
    {
        // Seen 2026-08-19 (web_search "noop", then the work done right). Counted, it would turn one
        // random scenario per run red; it is recorded as a finding instead.
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Search("mcp__localhost-1234__web_search", "noop", maxResults: 1),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        ScenarioChecks.Failures(Timer() with { CallCeiling = 1 }, recording).ShouldBeEmpty();
    }

    [Theory]
    // Every shape the tic has been seen in, from the dumps. What they share is not the wording
    // ("timer" reads like a real question) but asking for one result that goes unread.
    [InlineData("")]
    [InlineData("noop")]
    [InlineData("ignore")]
    [InlineData("site:example.com")]
    [InlineData("timer")]
    [InlineData("site:local Ziggurat")]
    [InlineData("site: local Pasta al pesto")]
    public async Task AOneResultProbe_IsNotCountedWhateverItsQuery(string query)
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Search("mcp__localhost-1234__web_search", query, maxResults: 1),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        ScenarioChecks.Failures(Timer() with { CallCeiling = 1 }, recording).ShouldBeEmpty();
    }

    [Theory]
    // Across every armed dump, genuine searches ask for 5, 10 or 20 results and probes for 1.
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(20)]
    public async Task AGenuineSearch_IsNeverOneResult(int maxResults)
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Search(
                "mcp__localhost-1234__web_search", "temporizadores de pasta", maxResults: maxResults),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldHaveSingleItem().ShouldContain("web_search");
    }

    [Fact]
    public async Task ASearchThatActuallyAsksSomething_IsStillAnUnnecessaryCall()
    {
        var recording = await ScriptedTurn.RunAsync(
            "listo",
            ScriptedTurn.Search("mcp__localhost-1234__web_search", "temporizadores de pasta"),
            ScriptedTurn.Call(Create, "/timers/pasta/timer.json"));

        ScenarioChecks.Failures(Timer(), recording)
            .ShouldHaveSingleItem().ShouldContain("web_search");
    }
}