using Domain.Conversations;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// A worker's run read as the steps a page draws inside the call that ran it: as it streams, and as kept.
public class WorkerStepsTests
{
    private static FunctionCallContent Call(string id, string name = "glob") =>
        new(id, name, new Dictionary<string, object?> { ["pattern"] = "*" });

    [Fact]
    public void ReasoningIsOneStep_OnceTheWorkerMovesOn()
    {
        var reader = new WorkerSteps();

        reader.Read([new TextReasoningContent("look"), new TextReasoningContent("ing")]).ShouldBeEmpty();
        var steps = reader.Read([Call("w1")]);

        steps.Select(s => s.At).ShouldBe([0, 1]);
        steps[0].Reasoning.ShouldBe("looking");
        steps[1].Tool.ShouldNotBeNull().Name.ShouldBe("glob");
    }

    [Fact]
    public void AnAnswer_GoesToItsCallsPlace()
    {
        var reader = new WorkerSteps();
        reader.Read([Call("w1"), Call("w2")]);

        var step = reader.Read([new FunctionResultContent("w2", "b.txt")]).ShouldHaveSingleItem();

        step.At.ShouldBe(1);
        step.Tool.ShouldNotBeNull().Outcome.ShouldBe(ToolCallOutcome.Done);
        step.Tool.Name.ShouldBeNull();
    }

    [Fact]
    public void TheWorkersWords_AreNoStep_AndEndItsReasoning()
    {
        var reader = new WorkerSteps();
        reader.Read([new TextReasoningContent("thinking")]);

        reader.Read([new TextContent("the answer")]).ShouldHaveSingleItem().Reasoning.ShouldBe("thinking");
        reader.End().ShouldBeEmpty();
    }

    [Fact]
    public void ReasoningTheRunEndedOn_IsAStepAtItsEnd()
    {
        var reader = new WorkerSteps();
        reader.Read([new TextReasoningContent("cut short")]);

        reader.End().ShouldHaveSingleItem().Reasoning.ShouldBe("cut short");
    }

    [Fact]
    public void AKeptRun_ReadsAsTheStepsItStreamed()
    {
        ChatMessage[] kept =
        [
            new(ChatRole.User, "find the files"),
            new(ChatRole.Assistant, [new TextReasoningContent("looking"), Call("w1")]),
            new(ChatRole.Tool, [new FunctionResultContent("w1", "a.txt")]),
            new(ChatRole.Assistant, "a.txt")
        ];

        var steps = WorkerSteps.Of(kept);

        steps.Select(s => s.At).ShouldBe([0, 1]);
        steps[0].Reasoning.ShouldBe("looking");
        var call = steps[1].Tool.ShouldNotBeNull();
        call.Name.ShouldBe("glob");
        call.Result.ShouldBe("a.txt");
    }
}