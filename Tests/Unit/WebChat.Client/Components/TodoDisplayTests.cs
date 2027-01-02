using System.Text.Json;
using Domain.DTOs.WebChat;
using Domain.Tools.Todo;
using Shouldly;
using WebChat.Client.Components.Chat;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class TodoDisplayTests
{
    private static ToolCallStep Answered(string id, params (string Content, string Status)[] items) => new()
    {
        CallId = id,
        Name = TodoTools.Write,
        Arguments = "{}",
        Result = JsonSerializer.Serialize(new { todos = items.Select((i, at) => new { item = at + 1, content = i.Content, status = i.Status }) }),
        Outcome = ToolCallOutcome.Done
    };

    private static ToolCallStep Changes(string id, ToolCallOutcome? outcome, params object[] todos) => new()
    {
        CallId = id, Name = TodoTools.Write, Arguments = JsonSerializer.Serialize(new { todos }), Outcome = outcome,
        Result = outcome is null ? null : "refused"
    };

    private static ToolCallStep Glob(string id) => new() { CallId = id, Name = "domain__filesystem__glob", Outcome = ToolCallOutcome.Done };

    private static IReadOnlyList<ActivityStep> Activity(params ToolCallStep[] calls) =>
        TurnLayout.Rows([new ChatMessageModel { Role = "user", Content = "go" }, .. calls.Select(c => new ChatMessageModel { Role = "assistant", Tools = [c] })])[^1]
            .Activity!;

    private static IReadOnlyList<string?> Lists(IReadOnlyList<ActivityStep> activity, bool live) =>
    [
        .. TurnLayout.Segments(activity, "k", live).Select(s => TodoDisplay.ListOf(s.Todos) is { } list
            ? string.Join(", ", list.Items.Select(i => $"{i.Content}: {TodoList.WordFor(i.Status)}"))
            : null)
    ];

    [Fact]
    public void AReply_ShowsTheListItWroteLast() =>
        Lists(Activity(
            Answered("t1", ("model it", "in_progress")), Glob("g1"),
            Answered("t2", ("model it", "completed")), Glob("g2")), live: true).ShouldBe(["model it: completed"]);

    [Fact]
    public void AReplyThatWroteNone_ShowsNone() => Lists(Activity(Glob("g1")), live: true).ShouldBe([null]);

    // The list is the reply's, not one of its groups': split where the conversation was summarised, it stays with
    // the group the reply is at work in.
    [Fact]
    public void AReplySplitByASummary_ShowsItsListInItsLastGroup() =>
        Lists(Activity(
            Answered("t1", ("model it", "in_progress")) with { Compacted = new CompactionMark(900, 120) },
            Glob("g1")), live: true).ShouldBe([null, "model it: in_progress"]);

    // What the model goes on from is the list a call was answered with.
    [Theory]
    [InlineData(null, true, "model it: completed, paint it: in_progress")]
    [InlineData(null, false, "model it: in_progress, paint it: pending")]
    [InlineData(ToolCallOutcome.Failed, true, "model it: in_progress, paint it: pending")]
    public void ACallNotAnswered_CountsOnlyWhileTheReplyIsAtWork_AndOneRefusedNever(ToolCallOutcome? outcome, bool live, string shown) =>
        Lists(Activity(
            Answered("t1", ("model it", "in_progress"), ("paint it", "pending")),
            Changes("t2", outcome, new { item = 1, status = "completed" }),
            Changes("t3", outcome, new { item = 2, status = "in_progress" })), live).ShouldBe([shown]);

    // A new list shows as it is written. A change to one an earlier reply wrote has nothing here to be made on, and
    // waits for its answer, which has the list whole.
    [Fact]
    public void WithNoListAnsweredYet_ANewOneShows_AndAChangeWaits()
    {
        Lists(Activity(Changes("t1", null, new { content = "model it" })), live: true).ShouldBe(["model it: pending"]);
        Lists(Activity(Changes("t1", null, new { item = 2, status = "completed" })), live: true).ShouldBe([null]);
    }

    // In its card, and in the line of a reply at work, in place of the name of whichever argument comes first.
    [Fact]
    public void ACallThatWroteAList_IsSummedUpByHowFarItIs()
    {
        var call = Answered("t1", ("model it", "completed"), ("paint it", "in_progress"), ("show it", "pending"));

        ToolDisplay.Summary(call).ShouldBe("1 of 3 done");
        ActivitySummary.Of(Activity(call), live: true, answered: false).Preview.ShouldBe("1 of 3 done");
        ToolDisplay.Summary(Answered("t2")).ShouldBe("cleared");
    }
}