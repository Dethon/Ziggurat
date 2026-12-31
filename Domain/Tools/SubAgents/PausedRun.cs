using System.Text.Json.Nodes;
using Domain.Conversations;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Tools.SubAgents;

// What a parent is told of a worker paused while still at work (SubAgentRunTool): that this is a look and no
// failure, and enough of what it did last to tell work that moves on from work that goes in circles. Said as
// an error it read as a verdict, and a parent took over a job its worker was one check from finishing.
public static class PausedRun
{
    public const int CallsShown = 8;

    private const int CallLength = 200;
    private const int WordsLength = 600;

    private const string Routine =
        "Still at work, and paused for you to look at how it is going. This is routine: nothing failed and no deadline passed.";

    private const string LastStepCut =
        " Its last step outlasted the pause and was cut short, so that one may need doing again.";

    private const string Next =
        "Usually, call again with this runId and no prompt, and it carries on with its task. Give it a prompt, leave it "
        + "or take over where there is a reason to: its calls go in circles, the work went the wrong way, or what is "
        + "done already is enough for you.";

    // before: what its run held as this stretch of work began. said: what it did in this one.
    public static JsonObject Of(IReadOnlyList<ChatMessage> before, IEnumerable<ChatMessage> said, TimeSpan worked, bool cutShort)
    {
        var contents = said.SelectMany(m => m.Contents).ToList();
        var calls = contents.OfType<FunctionCallContent>().ToList();
        var stretches = Stretches(before);
        return new JsonObject
        {
            ["status"] = "paused",
            ["message"] = cutShort ? Routine + LastStepCut : Routine,
            ["workedMinutes"] = (int)Math.Round((worked + stretches.Aggregate(TimeSpan.Zero, (sum, s) => sum + s)).TotalMinutes),
            ["stretches"] = stretches.Count + 1,
            ["calls"] = calls.Count,
            ["lastCalls"] = new JsonArray([.. calls.TakeLast(CallsShown).Select(call => JsonValue.Create(Line(call)))]),
            ["lastWords"] = LastWords(contents) is { } words ? ToolSteps.Cut(words, WordsLength) : null,
            ["next"] = Next
        };
    }

    // How long each earlier stretch of the run took: from the first thing the worker did after a message its
    // parent sent to the last.
    private static IReadOnlyList<TimeSpan> Stretches(IReadOnlyList<ChatMessage> run)
    {
        int[] starts = [.. run.Index().Where(x => x.Item.Role == ChatRole.User).Select(x => x.Index), run.Count];
        return
        [
            .. starts.Zip(starts.Skip(1), (from, to) => run.Take(to).Skip(from + 1).Select(m => m.GetTimestamp()).OfType<DateTimeOffset>().ToList())
                .Select(at => at.Count == 0 ? TimeSpan.Zero : at.Max() - at.Min())
        ];
    }

    private static string Line(FunctionCallContent call) => ToolSteps.Cut(
        $"{ToolSteps.BareName(call.Name)}({string.Join(", ", (call.Arguments ?? new Dictionary<string, object?>()).Select(a => $"{a.Key}: {a.Value}"))})",
        CallLength);

    // What it said last, or thought where it said nothing.
    private static string? LastWords(IReadOnlyList<AIContent> contents) =>
        contents.OfType<TextContent>().Select(c => c.Text).LastOrDefault(text => !string.IsNullOrWhiteSpace(text))
        ?? contents.OfType<TextReasoningContent>().Select(c => c.Text).LastOrDefault(text => !string.IsNullOrWhiteSpace(text));
}