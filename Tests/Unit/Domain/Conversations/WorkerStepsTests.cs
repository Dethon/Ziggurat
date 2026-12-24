using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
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

    // An error the run went on past, on the call it came after: the last the worker had made.
    [Fact]
    public void AnErrorTheRunWentOnPast_IsOnTheLastCall()
    {
        var reader = new WorkerSteps();
        reader.Read([new ErrorContent("before any call")]).ShouldBeEmpty();
        reader.Read([Call("w1"), Call("w2"), new FunctionResultContent("w2", "b"), new FunctionResultContent("w1", "a")]);

        var step = reader.Read([new ErrorContent("overloaded")]).ShouldHaveSingleItem();

        (step.At, step.Tool!.CallId).ShouldBe((1, "w2"));
        step.Tool.ErrorsAfter.ShouldBe(["overloaded"]);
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

    // A run summarised while its worker was at work is said where a reply's own summary is: on the last
    // call of the round it ended with (ToolCallStep.Compacted), as it is begun and again as it is
    // written, each at that call's place so a page folds them into the call it already drew.
    [Fact]
    public void ARunSummarisedAfterARound_IsSaidOnTheCallTheRoundEndedWith()
    {
        var reader = new WorkerSteps();
        var round = reader.Read([Call("w1"), Call("w2"), new FunctionResultContent("w1", "a.txt"), new FunctionResultContent("w2", "b.txt")]);

        var begun = reader.Read([new ConversationCompactedContent("w2", new CompactionMark(212_000))]);
        var written = reader.Read([new ConversationCompactedContent("w2", new CompactionMark(212_000, 31_000))]);

        begun.ShouldHaveSingleItem().At.ShouldBe(1);
        begun[0].Tool.ShouldNotBeNull().Compacted.ShouldBe(new CompactionMark(212_000));
        var drawn = WorkerStep.Upsert(null, [.. round, .. begun, .. written]);
        drawn.Select(s => s.Tool!.Compacted).ShouldBe([null, new CompactionMark(212_000, 31_000)]);
        drawn[1].Tool!.Result.ShouldBe("b.txt");
    }

    [Fact]
    public void ASummarySaidOfACallTheWorkerNeverMade_IsNoStep()
    {
        var reader = new WorkerSteps();
        reader.Read([Call("w1")]);

        reader.Read([new ConversationCompactedContent("another", new CompactionMark(212_000))]).ShouldBeEmpty();
    }

    // A reload draws the run as it streamed: the marks its summary keeps, each on its call.
    [Fact]
    public void AKeptRun_SaysWhereItWasSummarised()
    {
        var task = new ChatMessage(ChatRole.User, "find the files");
        task.SetWorkerCallId("call-1");
        ChatMessage[] kept =
        [
            task,
            new(ChatRole.Assistant, [Call("w1")]),
            new(ChatRole.Tool, [new FunctionResultContent("w1", "a.txt")]),
            new(ChatRole.Assistant, [Call("w2")]),
            new(ChatRole.Tool, [new FunctionResultContent("w2", "b.txt")]),
            new(ChatRole.Assistant, "a.txt and b.txt")
        ];

        var steps = WorkerSteps.ByCall(kept, new Dictionary<string, CompactionMark> { ["w1"] = new(212_000, 31_000) })["call-1"];

        steps.Select(s => s.Tool!.Compacted).ShouldBe([new CompactionMark(212_000, 31_000), null]);
    }
}