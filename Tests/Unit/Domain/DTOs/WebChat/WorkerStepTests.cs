using Domain.DTOs.WebChat;
using Shouldly;

namespace Tests.Unit.Domain.DTOs.WebChat;

// What a worker did inside the call that ran it, folded onto that call's step as it arrives.
public class WorkerStepTests
{
    private static ToolCallStep Run(params WorkerStep[] steps) => new() { CallId = "run-1", Steps = steps };

    private static ToolCallStep Call(string id, string? name = "glob") => new() { CallId = id, Name = name, Arguments = "{}" };

    private static ToolCallStep Answer(string id) => new() { CallId = id, Result = "ok", Outcome = ToolCallOutcome.Done };

    [Fact]
    public void AWorkersSteps_AreFoldedOntoTheCallThatRanIt_InTheirOrder()
    {
        var call = new ToolCallStep { CallId = "run-1", Name = "run_subagent", Arguments = "{}" };

        var merged = call
            .Merge(Run(new WorkerStep(1, Tool: Call("w1"))))
            .Merge(Run(new WorkerStep(0, Reasoning: "looking")));

        merged.Name.ShouldBe("run_subagent");
        merged.Steps.ShouldNotBeNull().Select(s => s.At).ShouldBe([0, 1]);
        merged.Steps[0].Reasoning.ShouldBe("looking");
    }

    [Fact]
    public void AWorkersCallAndItsAnswer_AreOneStep()
    {
        var merged = Run(new WorkerStep(0, Tool: Call("w1"))).Merge(Run(new WorkerStep(0, Tool: Answer("w1"))));

        var step = merged.Steps.ShouldNotBeNull().ShouldHaveSingleItem().Tool.ShouldNotBeNull();
        step.Name.ShouldBe("glob");
        step.Outcome.ShouldBe(ToolCallOutcome.Done);
    }

    // A resume hands a page steps it already drew.
    [Fact]
    public void AStepHandedAgain_ChangesNothing()
    {
        var once = Run(new WorkerStep(0, Reasoning: "looking"), new WorkerStep(1, Tool: Call("w1").Merge(Answer("w1"))));

        var twice = once.Merge(Run(new WorkerStep(0, Reasoning: "looking"))).Merge(Run(new WorkerStep(1, Tool: Call("w1"))));

        twice.Steps.ShouldBe(once.Steps);
    }

    [Fact]
    public void AStepWithNoWorkerSteps_KeepsTheOnesItsCallHad()
    {
        var merged = Run(new WorkerStep(0, Reasoning: "looking")).Merge(Answer("run-1"));

        merged.Steps.ShouldNotBeNull().ShouldHaveSingleItem();
        merged.Outcome.ShouldBe(ToolCallOutcome.Done);
    }

    // A page resuming a stream is handed a message's calls again once they moved on (StreamSeen): a
    // worker's step is the call that ran it moving on.
    [Fact]
    public void WhatAWorkerDid_IsProgressOfItsCall()
    {
        var bare = new ToolCallStep { CallId = "run-1", Name = "run_subagent" };
        var thinking = bare.Merge(Run(new WorkerStep(0, Reasoning: "looking")));
        var calling = thinking.Merge(Run(new WorkerStep(1, Tool: Call("w1"))));
        var answered = calling.Merge(Run(new WorkerStep(1, Tool: Answer("w1"))));

        int[] progress =
        [
            StreamSeen.ToolProgress([bare]), StreamSeen.ToolProgress([thinking]),
            StreamSeen.ToolProgress([calling]), StreamSeen.ToolProgress([answered])
        ];

        progress.ShouldBe([1, 2, 3, 4]);
    }
}