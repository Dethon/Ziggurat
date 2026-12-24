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
        var steps = ToolDisplay.WorkerSteps(Run(null, new WorkerStep(1, Tool: Glob(true)), new WorkerStep(0, Reasoning: "looking")), running: true);

        steps.Select(s => s.Kind).ShouldBe([ActivityKind.Reasoning, ActivityKind.Tool]);
        steps[0].Text.ShouldBe("looking");
        steps[1].Tool.ShouldNotBeNull().CallId.ShouldBe("w1");
    }

    [Fact]
    public void ACallThatRanNoWorker_HasNone()
    {
        ToolDisplay.WorkerSteps(Glob(true), running: false).ShouldBeEmpty();
    }

    // A worker's steps are one list inside its call's card, with no groups for a line to stand between
    // as a reply's summary does: where its run was summarised is a step of its own, after the call the
    // summary's round ended with.
    [Fact]
    public void WhereTheRunWasSummarised_IsAStepAfterTheCallItsRoundEndedWith()
    {
        var mark = new CompactionMark(212_000, 31_000);

        var steps = ToolDisplay.WorkerSteps(
            Run(ToolCallOutcome.Done, new WorkerStep(0, Tool: Glob(true) with { Compacted = mark }), new WorkerStep(1, Reasoning: "carrying on")),
            running: false);

        steps.Select(s => s.Kind).ShouldBe([ActivityKind.Tool, ActivityKind.Summary, ActivityKind.Reasoning]);
        steps[1].Summarised.ShouldBe(mark);
    }

    [Fact]
    public void AnErrorTheRunWentOnPast_IsAStepAfterTheCallItCameAfter()
    {
        var steps = ToolDisplay.WorkerSteps(
            Run(ToolCallOutcome.Done, new WorkerStep(0, Tool: Glob(true) with { ErrorsAfter = ["overloaded"] }), new WorkerStep(1, Reasoning: "carrying on")),
            running: false);

        steps.Select(s => s.Kind).ShouldBe([ActivityKind.Tool, ActivityKind.Error, ActivityKind.Reasoning]);
        steps[1].Text.ShouldBe("overloaded");
    }

    // As a reply's own (TurnLayout.Segments): a summary still being written is drawn while the worker is
    // at it and gone once its call answered (the run was cut off), and one taken back is drawn nowhere.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    public void ASummaryNotWritten_IsAStepOnlyWhileItIsBeingWritten(bool withdrawn, bool running, bool drawn)
    {
        var mark = new CompactionMark(212_000, Withdrawn: withdrawn);

        var steps = ToolDisplay.WorkerSteps(
            Run(running ? null : ToolCallOutcome.Done, new WorkerStep(0, Tool: Glob(true) with { Compacted = mark })), running);

        steps.Any(s => s.Kind == ActivityKind.Summary).ShouldBe(drawn);
    }

    // Folded, the card of a worker whose run is being summarised says so: the summary can take a while,
    // and nothing else the worker does is said meanwhile.
    [Fact]
    public void WhileItsRunIsBeingSummarised_AWorkerIsSaidToBeSummarising()
    {
        var call = Glob(true);

        ToolDisplay.WorkerDoing(Run(null, new WorkerStep(0, Tool: call with { Compacted = new CompactionMark(212_000) })), live: true)
            .ShouldBe("Summarising");
        ToolDisplay.WorkerDoing(Run(null, new WorkerStep(0, Tool: call with { Compacted = new CompactionMark(212_000, 31_000) })), live: true)
            .ShouldBe("Working");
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