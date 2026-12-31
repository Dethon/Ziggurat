using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Tools;
using Domain.Tools.SubAgents;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Unit.Domain.Monitor;

namespace Tests.Unit.Domain.SubAgents;

// A worker still at work when its time comes, over the loop and the history production runs one on: it is
// paused between two of its steps, and what its parent is told lets it go on.
public class SubAgentPauseTests
{
    private static readonly SubAgentDefinition _profile = new()
    {
        Id = "helper",
        Name = "Helper",
        McpServerEndpoints = [],
        PauseAfter = TimeSpan.FromMinutes(30),
        MaxPauseAfter = TimeSpan.FromMinutes(120),
        MaxStep = TimeSpan.FromMinutes(20)
    };

    private static readonly AgentKey _parent = new("100:200", "jonas");

    private readonly ArmedClock _clock = new(new DateTimeOffset(2026, 12, 31, 13, 0, 0, TimeSpan.Zero));
    private readonly InMemoryLines _lines = new();

    private SubAgentRunTool Tool(ScriptedModel model, LocalTool tool, bool keepsRuns = true) => new(
        new SubAgentRegistryOptions { SubAgents = [_profile] },
        new FeatureConfig(
            SubAgentFactory: (_, _) => new McpAgent(
                TestAgentSpec.Named("100:200") with { AgentId = "helper" },
                new ToolApprovalChatClient(model, Mock.Of<IToolApprovalHandler>(), "100:200", [tool.Tool.Name]),
                _lines.Store, NoOpMetricsPublisher.Instance, TimeProvider.System, [tool.Tool], []),
            RunsKeptUnder: keepsRuns ? _parent : null),
        _clock);

    private static string RunOf(JsonNode result) => result["runId"].ShouldNotBeNull(result.ToJsonString()).GetValue<string>();

    private static string? Text(JsonNode result, string field) => result[field]?.GetValue<string>();

    [Fact]
    public async Task AWorkerStillAtWorkAsItsTimeComes_FinishesItsStep_AndIsPausedBeforeTheNext()
    {
        var check = LocalTool.Held("check", "252 passed");
        var model = new ScriptedModel([check.Call("c1")], [new TextContent("All passed.")]);

        var running = Tool(model, check).RunAsync("helper", "make the checks faster");
        await check.Started;
        _clock.Advance(TimeSpan.FromMinutes(30));
        running.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMinutes(5));
        check.Finish();
        var paused = await running;

        Text(paused, "status").ShouldBe("paused", paused.ToJsonString());
        paused.AsObject().ContainsKey("ok").ShouldBeFalse();
        paused["workedMinutes"]!.GetValue<int>().ShouldBe(35);
        model.Requests.Count.ShouldBe(1);
        _lines.Line(new WorkerRunKey(_parent, RunOf(paused)).ToString())[^1]
            .Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!.ToString().ShouldBe("252 passed");
    }

    [Fact]
    public async Task APausedWorker_NamedAgain_GoesOnFromItsLastStep()
    {
        var check = LocalTool.Held("check", "252 passed");
        var model = new ScriptedModel([check.Call("c1")], [new TextContent("All passed.")]);
        var tool = Tool(model, check);
        var running = tool.RunAsync("helper", "make the checks faster");
        await check.Started;
        _clock.Advance(TimeSpan.FromMinutes(30));
        check.Finish();
        var paused = await running;

        var done = await tool.RunAsync("helper", runId: RunOf(paused));

        Text(done, "status").ShouldBe("completed", done.ToJsonString());
        Text(done, "result").ShouldBe("All passed.");
        var read = model.Requests[1];
        read.ShouldContain(m => m.Text.Contains("make the checks faster"));
        read.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem();
        read[^1].Text.ShouldContain(SubAgentRunTool.CarryOnPrompt);
    }

    // Its last answer was being written as the time came: there is no step after it to stop before.
    [Fact]
    public async Task AWorkerThatAnswersAsItsTimeComes_IsDone()
    {
        var check = LocalTool.Answering("check", "252 passed");
        var model = new ScriptedModel([check.Call("c1")], [new TextContent("All passed.")]);
        var answer = model.Hold(1);

        var running = Tool(model, check).RunAsync("helper", "make the checks faster");
        await Eventually.Until(() => model.Requests.Count == 2, "the worker to be asked for its answer");
        _clock.Advance(TimeSpan.FromMinutes(31));
        answer();
        var done = await running;

        Text(done, "status").ShouldBe("completed", done.ToJsonString());
        Text(done, "result").ShouldBe("All passed.");
    }

    [Fact]
    public async Task AStepThatOutlastsThePause_IsCutShort_AndTheRunCanStillGoOn()
    {
        var check = LocalTool.Held("check", "252 passed");
        var model = new ScriptedModel(
            [new TextContent("Running the checks."), check.Call("c1")], [new TextContent("I will not run them again.")]);
        var tool = Tool(model, check);

        var running = tool.RunAsync("helper", "make the checks faster");
        await check.Started;
        _clock.Advance(TimeSpan.FromMinutes(30));
        running.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMinutes(20));
        var paused = await running;

        Text(paused, "status").ShouldBe("paused", paused.ToJsonString());
        Text(paused, "message")!.ShouldContain("cut short");
        Text(await tool.RunAsync("helper", runId: RunOf(paused)), "status").ShouldBe("completed");
    }

    // Enough for its parent to tell work that moves on from work that goes in circles, on what it did last.
    [Fact]
    public async Task APausedWorker_SaysHowLongItHasWorked_AndWhatItDidLast()
    {
        var run = new WorkerRunKey(_parent, "0a1b2c3d");
        var began = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        await _lines.Store.AppendMessagesAsync(run.ToString(),
        [
            new ChatMessage(ChatRole.User, "make the checks faster"),
            said(began, new FunctionCallContent("c0", "check", new Dictionary<string, object?>())),
            said(began.AddMinutes(31), new TextContent("Halfway."))
        ]);
        var press = LocalTool.Held("domain__filesystem__exec", "pressed");
        var model = new ScriptedModel(
        [
            new TextContent("Pressing it again."),
            new FunctionCallContent("c1", press.Tool.Name, new Dictionary<string, object?>
            {
                ["path"] = "/sandbox", ["command"] = "./press " + new string('x', 500)
            })
        ]);

        var running = Tool(model, press).RunAsync("helper", runId: run.RunId);
        await press.Started;
        _clock.Advance(TimeSpan.FromMinutes(30));
        press.Finish();
        var paused = await running;

        paused["workedMinutes"]!.GetValue<int>().ShouldBe(61, paused.ToJsonString());
        paused["stretches"]!.GetValue<int>().ShouldBe(2);
        paused["calls"]!.GetValue<int>().ShouldBe(1);
        var call = paused["lastCalls"]!.AsArray().ShouldHaveSingleItem()!.GetValue<string>();
        call.ShouldStartWith("exec(path: /sandbox, command: ./press xxx");
        call.Length.ShouldBeLessThan(300);
        Text(paused, "lastWords").ShouldBe("Pressing it again.");
        Text(paused, "next")!.ShouldContain("runId");

        static ChatMessage said(DateTimeOffset at, AIContent content)
        {
            var message = new ChatMessage(ChatRole.Assistant, [content]);
            message.SetTimestamp(at);
            return message;
        }
    }

    [Fact]
    public async Task APausedWorker_ShowsItsLastCallsAlone_AndCountsThemAll()
    {
        var press = LocalTool.Answering("press", "pressed");
        var last = LocalTool.Held("last", "pressed");
        var model = new ScriptedModel([.. Enumerable.Range(0, 20).Select(i => press.Call($"c{i}"))], [last.Call("c20")]);
        var tool = new SubAgentRunTool(
            new SubAgentRegistryOptions { SubAgents = [_profile] },
            new FeatureConfig(
                SubAgentFactory: (_, _) => new McpAgent(
                    TestAgentSpec.Named("100:200") with { AgentId = "helper" },
                    new ToolApprovalChatClient(model, Mock.Of<IToolApprovalHandler>(), "100:200", ["press", "last"]),
                    _lines.Store, NoOpMetricsPublisher.Instance, TimeProvider.System, [press.Tool, last.Tool], []),
                RunsKeptUnder: _parent),
            _clock);

        var running = tool.RunAsync("helper", "press it");
        await last.Started;
        _clock.Advance(TimeSpan.FromMinutes(30));
        last.Finish();
        var paused = await running;

        paused["calls"]!.GetValue<int>().ShouldBe(21, paused.ToJsonString());
        var shown = paused["lastCalls"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        shown.Count.ShouldBe(PausedRun.CallsShown);
        shown[^1].ShouldBe("last()");
    }

    // Its parent may know the task to be longer or shorter than most. Never past the longest the profile
    // allows, or the look at one that goes in circles would never come.
    [Theory]
    [InlineData(5, 5)]
    [InlineData(90, 90)]
    [InlineData(100_000, 120)]
    [InlineData(0, 1)]
    public async Task AWorkerGivenATimeOfItsOwn_IsPausedThen_WithinWhatItsProfileAllows(int asked, int minutes)
    {
        var check = LocalTool.Held("check", "252 passed");
        var model = new ScriptedModel([check.Call("c1")], [new TextContent("All passed.")]);

        var running = Tool(model, check).RunAsync("helper", "make the checks faster", pauseAfterMinutes: asked);
        await check.Started;
        _clock.IsLive(TimeSpan.FromMinutes(minutes)).ShouldBeTrue();
        _clock.Advance(TimeSpan.FromMinutes(minutes));
        check.Finish();
        var paused = await running;

        Text(paused, "status").ShouldBe("paused", paused.ToJsonString());
        paused["workedMinutes"]!.GetValue<int>().ShouldBe(minutes);
    }

    [Fact]
    public void EachSubagent_IsOfferedWithItsUsualPauseAndItsLongest() =>
        Tool(new ScriptedModel(), LocalTool.Answering("check", "")).Description
            .ShouldContain("\"helper\": Helper (paused every 30 minutes, or as you say up to 120)");

    // Nothing could carry it on, so nothing says it could be.
    [Fact]
    public async Task WhereNoRunIsKept_AWorkerStillAtWorkAsItsTimeComes_IsATimeout()
    {
        var check = LocalTool.Held("check", "252 passed");

        var running = Tool(new ScriptedModel([check.Call("c1")]), check, keepsRuns: false).RunAsync("helper", "make the checks faster");
        await check.Started;
        _clock.Advance(TimeSpan.FromMinutes(30));
        check.Finish();
        var result = await running;

        Text(result, "errorCode").ShouldBe(ToolError.Codes.Timeout, result.ToJsonString());
        result.AsObject().ContainsKey("runId").ShouldBeFalse();
        result.AsObject().ContainsKey("hint").ShouldBeFalse();
    }
}