using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs;
using Domain.Tools.SubAgents;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Eval.Harness;

namespace Tests.Eval.Fixtures;

// The stand-in worker under the deployment's own tool, so what a scenario's parent reads of a paused one is
// what it would read of a real one.
public class CannedSubAgentsTests
{
    private readonly PinnedClock _clock = new(new FakeTimeProvider());

    private SubAgentRunTool Tool(CannedSubAgents workers) => new(
        new SubAgentRegistryOptions { SubAgents = [new SubAgentDefinition { Id = "jonas-worker", Name = "Worker", McpServerEndpoints = [] }] },
        new FeatureConfig(
            SubAgentFactory: (definition, _) => workers.Spawn(definition),
            RunsKeptUnder: workers.KeepsRuns ? new AgentKey("1:1", "jonas") : null),
        _clock);

    [Fact]
    public async Task AWorkerThatPauses_IsPausedAsManyTimesAsDeclared_ThenAnswers()
    {
        var workers = new CannedSubAgents("Son 37.",
        [
            new WorkerPause("Llevo doce.", "http://a.local/1", "http://a.local/2"),
            new WorkerPause("Llevo treinta.", "http://a.local/3")
        ], _clock);
        var tool = Tool(workers);

        var first = await tool.RunAsync("jonas-worker", "cuenta");
        var second = await tool.RunAsync("jonas-worker", runId: Text(first, "runId"));
        var done = await tool.RunAsync("jonas-worker", runId: Text(first, "runId"));

        Text(first, "status").ShouldBe("paused", first.ToJsonString());
        Text(first, "lastWords").ShouldBe("Llevo doce.");
        first["calls"]!.GetValue<int>().ShouldBe(2);
        first["workedMinutes"]!.GetValue<int>().ShouldBe(30);
        Text(second, "status").ShouldBe("paused");
        second["workedMinutes"]!.GetValue<int>().ShouldBe(60);
        Text(done, "result").ShouldBe("Son 37.");
        workers.Delegations.Select(d => d.Prompt).ShouldBe(["cuenta", SubAgentRunTool.CarryOnPrompt, SubAgentRunTool.CarryOnPrompt]);
    }

    [Fact]
    public async Task AWorkerThatDoesNotPause_AnswersAtOnce_AndNamesNoRun()
    {
        var done = await Tool(new CannedSubAgents("Hecho.", [], _clock)).RunAsync("jonas-worker", "cuenta");

        Text(done, "result").ShouldBe("Hecho.");
        done.AsObject().ContainsKey("runId").ShouldBeFalse();
    }

    private static string? Text(JsonNode result, string field) => result[field]?.GetValue<string>();
}