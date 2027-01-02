using System.Text.Json;
using Domain.DTOs.WebChat;
using Domain.Tools.Todo;
using Shouldly;
using WebChat.Client.Components.Chat;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class TodoDisplayTests
{
    private static ToolCallStep Writes(string id, ToolCallOutcome? outcome, params (string Content, string Status)[] items) => new()
    {
        CallId = id,
        Name = TodoTools.Write,
        Arguments = JsonSerializer.Serialize(new { todos = items.Select(i => new { content = i.Content, status = i.Status }) }),
        Outcome = outcome
    };

    private static ToolCallStep Glob(string id) => new() { CallId = id, Name = "domain__filesystem__glob", Outcome = ToolCallOutcome.Done };

    private static IReadOnlyList<ActivityStep> Activity(params ToolCallStep[] calls) =>
        TurnLayout.Rows([new ChatMessageModel { Role = "user", Content = "go" }, .. calls.Select(c => new ChatMessageModel { Role = "assistant", Tools = [c] })])[^1]
            .Activity!;

    private static IReadOnlyList<string?> Lists(IReadOnlyList<ActivityStep> activity, bool live) =>
        [.. TurnLayout.Segments(activity, "k", live).Select(s => s.Todos?.CallId)];

    [Fact]
    public void AReply_ShowsTheListItWroteLast() =>
        Lists(Activity(
            Writes("t1", ToolCallOutcome.Done, ("model it", "in_progress")), Glob("g1"),
            Writes("t2", ToolCallOutcome.Done, ("model it", "completed")), Glob("g2")), live: true).ShouldBe(["t2"]);

    [Fact]
    public void AReplyThatWroteNone_ShowsNone() => Lists(Activity(Glob("g1")), live: true).ShouldBe([null]);

    // The list is the reply's, not one of its groups': split where the conversation was summarised, it stays with
    // the group the reply is at work in.
    [Fact]
    public void AReplySplitByASummary_ShowsItsListInItsLastGroup() =>
        Lists(Activity(
            Writes("t1", ToolCallOutcome.Done, ("model it", "in_progress")) with { Compacted = new CompactionMark(900, 120) },
            Glob("g1")), live: true).ShouldBe([null, "t1"]);

    // What the model goes on from is the list of a call that was answered.
    [Theory]
    [InlineData(null, true, "t2")]
    [InlineData(null, false, "t1")]
    [InlineData(ToolCallOutcome.Failed, true, "t1")]
    public void ACallNotAnswered_CountsOnlyWhileTheReplyIsAtWork_AndOneRefusedNever(ToolCallOutcome? outcome, bool live, string shown) =>
        Lists(Activity(
            Writes("t1", ToolCallOutcome.Done, ("model it", "in_progress")),
            Writes("t2", outcome, ("model it", "completed"))), live).ShouldBe([shown]);

    // In its card, and in the line of a reply at work, in place of the name of whichever argument comes first.
    [Fact]
    public void ACallThatWroteAList_IsSummedUpByHowFarItIs()
    {
        var call = Writes("t1", null, ("model it", "completed"), ("paint it", "in_progress"), ("show it", "pending"));

        ToolDisplay.Summary(call).ShouldBe("1 of 3 done");
        ActivitySummary.Of(Activity(call), live: true, answered: false).Preview.ShouldBe("1 of 3 done");
        ToolDisplay.Summary(Writes("t2", null)).ShouldBe("cleared");
    }
}