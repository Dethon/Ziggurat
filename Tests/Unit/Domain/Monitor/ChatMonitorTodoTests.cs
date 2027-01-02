using System.Text.Json;
using Domain.Agents;
using Domain.Tools.Todo;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// The to-do list through the agent the deployment builds: what a call reads back is what the conversation
// holds, whichever turn wrote it, and nobody is asked for leave.
public class ChatMonitorTodoTests
{
    private static FunctionCallContent Write(string callId, params object[] todos) => new(
        callId, TodoTools.Write, new Dictionary<string, object?> { ["todos"] = JsonSerializer.SerializeToElement(todos) });

    private static FunctionCallContent Read(string callId) => new(callId, TodoTools.Read, new Dictionary<string, object?>());

    private static IReadOnlyList<string> AnsweredWith(ToolLoopRun run, string callId) =>
    [
        .. TodoList.In(ToolResult.Of(run.Line().SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId)).Json)!
            .Items.Select(i => $"{i.Number} {TodoList.WordFor(i.Status)}: {i.Content}")
    ];

    [Fact]
    public async Task AList_IsChangedItemByItem_AndReadBackInALaterTurn_AndNobodyIsAsked()
    {
        var model = new ScriptedModel(
            [Write("w1", new { content = "model the body", status = "in_progress" }, new { content = "paint it" })],
            [Write("w2", new { item = 1, status = "completed" }), Write("w3", new { item = 2, status = "in_progress" })],
            [new TextContent("The body is done.")],
            [Read("r1")]);
        // None whitelisted: a call somebody had to allow is turned down here.
        await using var run = new ToolLoopRun(model, [], refused: [.. TodoTools.Create().Select(LocalTool.Offered)]);

        run.Send("make a dragon");
        await run.AdmittedSoFarAsync();
        run.Send("go on");
        await run.FinishAsync();

        AnsweredWith(run, "w1").ShouldBe(["1 in_progress: model the body", "2 pending: paint it"]);
        AnsweredWith(run, "w3").ShouldBe(["1 completed: model the body", "2 in_progress: paint it"]);
        AnsweredWith(run, "r1").ShouldBe(AnsweredWith(run, "w3"));
    }
}