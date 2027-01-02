using System.Text.Json;
using Domain.Tools.Todo;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// The to-do list through the agent the deployment builds: what a call reads back is what the conversation
// holds, whichever turn wrote it, and nobody is asked for leave.
public class ChatMonitorTodoTests
{
    private static FunctionCallContent Write(string callId, params (string Content, string Status)[] items) => new(
        callId, TodoTools.Write, new Dictionary<string, object?>
        {
            ["todos"] = JsonSerializer.SerializeToElement(items.Select(i => new { content = i.Content, status = i.Status }))
        });

    private static FunctionCallContent Read(string callId) => new(callId, TodoTools.Read, new Dictionary<string, object?>());

    private static string ResultOf(ToolLoopRun run, string callId) => run.Line()
        .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result!.ToString()!;

    [Fact]
    public async Task AList_IsReadBackWithinItsTurnAndInALaterOne_AndNobodyIsAsked()
    {
        var model = new ScriptedModel(
            [Write("w1", ("model the body", "in_progress"), ("paint it", "pending"))],
            [Write("w2", ("model the body", "completed"))],
            [Read("r1")],
            [new TextContent("The body is done.")],
            [Read("r2")]);
        // None whitelisted: a call somebody had to allow is turned down here.
        await using var run = new ToolLoopRun(model, [], refused: [.. TodoTools.Create().Select(LocalTool.Offered)]);

        run.Send("make a dragon");
        await run.AdmittedSoFarAsync();
        run.Send("go on");
        await run.FinishAsync();

        ResultOf(run, "w1").ShouldContain("\"unfinished\": 2");
        ResultOf(run, "w2").ShouldContain("paint it");
        ResultOf(run, "r1").ShouldContain("model the body");
        ResultOf(run, "r1").ShouldNotContain("paint it");
        ResultOf(run, "r2").ShouldBe(ResultOf(run, "r1"));
    }
}