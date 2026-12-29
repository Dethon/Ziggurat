using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What a running reply has said and called since its last finished round of tools, for a side chat: none of it is a
// message a model can be sent yet. Said as text, a line to each thing, cut to a room of its own with the newest kept.
public static class ReplyUnderWay
{
    public const int MaxLength = 8_000;
    public const string EarlierLeftOut = "[… earlier left out …]";

    private const int MaxArgumentsLength = 2_000;
    private const int MaxResultLength = 2_000;

    public static string? Told(IReadOnlyList<ChatMessage> messages)
    {
        var answers = messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToLookup(r => r.CallId);
        return Newest([.. messages.Where(m => m.Role == ChatRole.Assistant).SelectMany(m => Told(m, answers))]);
    }

    private static IEnumerable<string> Told(ChatMessage message, ILookup<string, FunctionResultContent> answers) =>
    [
        .. new[] { Transcript.TextOf(message).Trim() }.Where(said => said.Length > 0).Select(said => $"assistant: {said}"),
        .. message.Contents.OfType<FunctionCallContent>().Select(call => Called(
            answers[call.CallId].LastOrDefault() is { } answer
                ? ToolSteps.Call(call).Merge(ToolSteps.Result(answer))
                : ToolSteps.Call(call)))
    ];

    private static string Called(ToolCallStep step)
    {
        var answer = step.Outcome switch
        {
            null => "(still running)",
            ToolCallOutcome.Declined => "(declined)",
            ToolCallOutcome.Failed => $"failed: {Cut(step.Result, MaxResultLength)}",
            _ => $"-> {Cut(step.Result, MaxResultLength)}"
        };
        return $"assistant called {ToolSteps.BareName(step.Name!)} {Cut(step.Arguments, MaxArgumentsLength)} {answer}";
    }

    private static string Cut(string? text, int max) =>
        text is null ? "" : text.Length <= max ? text : $"{text[..max]}…";

    private static string? Newest(IReadOnlyList<string> told)
    {
        // A loop: each line's room is what the newer ones left, and the first that finds none ends it.
        var kept = new List<string>();
        var left = MaxLength;
        foreach (var line in told.Reverse().TakeWhile(line => kept.Count == 0 || line.Length + 1 <= left))
        {
            kept.Insert(0, line.Length <= left ? line : $"…{line[^(left - 1)..]}");
            left -= line.Length + 1;
        }

        return kept.Count == 0 ? null
            : string.Join('\n', kept.Count == told.Count ? kept : [EarlierLeftOut, .. kept]);
    }
}