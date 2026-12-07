using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

// What a worker did inside the call that ran it, as the card of that call draws it.
public class WorkerStepsDisplayTests
{
    private static ToolCallStep Run(ToolCallOutcome? outcome, params WorkerStep[] steps) =>
        new() { CallId = "run-1", Name = "domain__subagents__run_subagent", Outcome = outcome, Steps = steps };

    private static ToolCallStep Glob(bool answered) =>
        new() { CallId = "w1", Name = "mcp__vault__glob", Arguments = "{}", Outcome = answered ? ToolCallOutcome.Done : null };

    [Fact]
    public void AWorkersSteps_AreDrawnAsAReplysAre_InTheirOrder()
    {
        var steps = ToolDisplay.WorkerSteps(Run(null, new WorkerStep(1, Tool: Glob(true)), new WorkerStep(0, Reasoning: "looking")));

        steps.Select(s => s.Kind).ShouldBe([ActivityKind.Reasoning, ActivityKind.Tool]);
        steps[0].Text.ShouldBe("looking");
        steps[1].Tool.ShouldNotBeNull().CallId.ShouldBe("w1");
    }

    [Fact]
    public void ACallThatRanNoWorker_HasNone()
    {
        ToolDisplay.WorkerSteps(Glob(true)).ShouldBeEmpty();
    }

    // Folded, a running worker's card says what the worker is doing now.
    [Fact]
    public void WhileItsCallRuns_AWorkerIsSaidToBeDoingItsLatestStep()
    {
        ToolDisplay.WorkerDoing(Run(null, new WorkerStep(0, Reasoning: "looking")), live: true).ShouldBe("Thinking");
        ToolDisplay.WorkerDoing(Run(null, new WorkerStep(0, Tool: Glob(false))), live: true).ShouldBe("Running glob");
    }

    [Fact]
    public void OnceItsCallAnswered_OrItsReplyIsOver_AWorkerIsDoingNothing()
    {
        ToolDisplay.WorkerDoing(Run(ToolCallOutcome.Done, new WorkerStep(0, Reasoning: "looking")), live: true).ShouldBeNull();
        ToolDisplay.WorkerDoing(Run(null, new WorkerStep(0, Reasoning: "looking")), live: false).ShouldBeNull();
        ToolDisplay.WorkerDoing(Glob(false), live: true).ShouldBeNull();
    }
}