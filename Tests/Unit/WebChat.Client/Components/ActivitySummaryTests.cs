using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class ActivitySummaryTests
{
    private static ActivityStep Tool(string id, string name, ToolCallOutcome? outcome = null, string args = "{}") =>
        new(ActivityKind.Tool, Tool: new ToolCallStep { CallId = id, Name = name, Arguments = args, Outcome = outcome });

    [Fact]
    public void Live_SaysWhatTheReplyIsDoingNow_AndTheLatestOfIt()
    {
        var running = ActivitySummary.Of([Tool("c1", "domain__filesystem__exec", args: """{"command":"ls ~"}""")], live: true, answered: false);
        (running.Title, running.Preview).ShouldBe(("Running exec", "ls ~"));

        var thinking = ActivitySummary.Of([new ActivityStep(ActivityKind.Reasoning, "first\nthen this")], live: true, answered: false);
        (thinking.Title, thinking.Preview).ShouldBe(("Thinking", "then this"));

        ActivitySummary.Of([], live: true, answered: false).Title.ShouldBe("Working");
    }

    // An error the reply is going on past is what it is at until something follows it; a call it had made is
    // running all the same.
    [Fact]
    public void Live_AnErrorTheReplyIsGoingOnPast_IsWhatItIsDoing_UnlessItsCallStillRuns()
    {
        var error = new ActivityStep(ActivityKind.Error, "Our servers are currently overloaded.");

        var again = ActivitySummary.Of([Tool("c1", "exec", ToolCallOutcome.Done), error], live: true, answered: false);
        (again.Title, again.Preview).ShouldBe(("Trying again", "Our servers are currently overloaded."));

        var running = ActivitySummary.Of([Tool("c1", "exec", args: """{"command":"ls ~"}"""), error], live: true, answered: false);
        (running.Title, running.Preview).ShouldBe(("Running exec", "ls ~"));

        var over = ActivitySummary.Of([Tool("c1", "exec", ToolCallOutcome.Done), error], live: false, answered: true);
        (over.Title, over.Failed, over.Ended).ShouldBe(("Used 1 tool", 0, null));
    }

    // Words a live reply is writing are drawn whole under the line, so the line does not repeat their tail.
    [Fact]
    public void Live_TheWordsBeingWritten_AreDrawnWhole_NotPreviewed()
    {
        ActivityStep[] steps = [Tool("c1", "mcp__x__glob", ToolCallOutcome.Done), new(ActivityKind.Words, "first\nthen this")];

        var writing = ActivitySummary.Of(steps, live: true, answered: false);
        (writing.Title, writing.Preview, writing.Writing).ShouldBe(("Writing", null, "first\nthen this"));

        ActivitySummary.Of(steps, live: false, answered: false).Writing.ShouldBeNull();
        ActivitySummary.Of([steps[1], steps[0]], live: true, answered: false).Writing.ShouldBeNull();
    }

    // Words a live reply said and then carried on from (a call, a thought) stay under the line, stacked in
    // the order said, until the reply ends: folded into the group at the next step, they were gone before
    // they could be read.
    [Fact]
    public void Live_TheWordsSaidBeforeCarryingOn_StayShown_Stacked_UntilTheReplyEnds()
    {
        ActivityStep[] steps =
        [
            new(ActivityKind.Words, "Looking at the battle rules."),
            Tool("c1", "mcp__x__glob", ToolCallOutcome.Done),
            new(ActivityKind.Words, "Two real issues."),
            new(ActivityKind.Reasoning, "which first"),
            Tool("c2", "mcp__x__read")
        ];

        var running = ActivitySummary.Of(steps, live: true, answered: false);
        running.Said.ShouldBe(["Looking at the battle rules.", "Two real issues."]);
        (running.Title, running.Writing).ShouldBe(("Running read", null));

        // The words being written are the writing, never said twice.
        var writing = ActivitySummary.Of([.. steps, new ActivityStep(ActivityKind.Words, "Full suite")], live: true, answered: false);
        writing.Said.ShouldBe(["Looking at the battle rules.", "Two real issues."]);
        writing.Writing.ShouldBe("Full suite");

        ActivitySummary.Of(steps, live: false, answered: true).Said.ShouldBeEmpty();
    }

    [Fact]
    public void Done_SaysWhatTheReplyDid_WhichTools_AndHowManyFailed()
    {
        var summary = ActivitySummary.Of(
        [
            new ActivityStep(ActivityKind.Reasoning, "hmm"),
            Tool("c1", "mcp__x__glob", ToolCallOutcome.Done),
            Tool("c2", "mcp__x__glob", ToolCallOutcome.Failed),
            Tool("c3", "mcp__y__read", ToolCallOutcome.Done)
        ], live: false, answered: true);

        (summary.Title, summary.Tools, summary.Failed, summary.Ended).ShouldBe(("Used 3 tools", 3, 1, null));
        summary.ToolNames.ShouldBe(["glob", "read"]);
        summary.Preview.ShouldBeNull();
    }

    [Fact]
    public void AReplyCutBeforeItAnswered_SaysWhatCutIt()
    {
        ActivitySummary.Of([Tool("c1", "glob", ToolCallOutcome.Done)], live: false, answered: false)
            .ShouldSatisfyAllConditions(s => s.Title.ShouldBe("Used 1 tool"), s => s.Ended.ShouldBe("Interrupted"));
        ActivitySummary.Of([Tool("c1", "delete", ToolCallOutcome.Declined)], live: false, answered: false)
            .Ended.ShouldBe("Turned down");
        ActivitySummary.Of([Tool("c1", "glob")], live: true, answered: false).Ended.ShouldBeNull();
    }

    [Fact]
    public void ManyToolNames_ShowTheFirstFewAndHowManyMore()
    {
        ActivitySummary.Of([.. Enumerable.Range(0, 5).Select(i => Tool($"c{i}", $"t{i}", ToolCallOutcome.Done))], false, true)
            .ToolNames.ShouldBe(["t0", "t1", "t2", "+2"]);
    }

    [Fact]
    public void ReasoningAlone_IsReasoning() =>
        ActivitySummary.Of([new ActivityStep(ActivityKind.Reasoning, "hmm")], false, true).Title.ShouldBe("Reasoning");
}