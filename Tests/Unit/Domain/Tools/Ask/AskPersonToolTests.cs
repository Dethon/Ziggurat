using System.Text.Json;
using Domain.Tools.Ask;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Ask;

public class AskPersonToolTests
{
    // Told only to go on by its own judgment, a model that had asked whether to place an order placed it.
    [Fact]
    public async Task AQuestionNobodyAnswered_IsNoLeaveToSpendOrToUndo()
    {
        var answer = JsonSerializer.SerializeToElement(await AskPersonTool.Create().InvokeAsync(
            new AIFunctionArguments { ["question"] = "Shall I order it?" }));

        answer.GetProperty("answered").GetBoolean().ShouldBeFalse();
        var message = answer.GetProperty("message").GetString().ShouldNotBeNull();
        message.ShouldContain("costs money");
        message.ShouldContain("cannot be undone");
        AskPersonTool.ToolDescription.ShouldContain("costs money");
    }
}