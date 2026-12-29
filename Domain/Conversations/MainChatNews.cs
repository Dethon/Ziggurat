using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What went on in the main chat since a side chat last read it: what its history holds past that message, and the
// reply being written there, which no history holds yet. Said as text, a line to each thing said or done, cut to a
// room of its own with the newest kept.
public static class MainChatNews
{
    public const int MaxLength = 8_000;
    public const string EarlierLeftOut = "[… earlier news left out …]";

    private const int MaxArgumentsLength = 300;
    private const int MaxResultLength = 600;

    // through: the last message the side chat read. One the main chat no longer holds (rewritten since) leaves nothing
    // to count from, so all of it is news. running: what the main chat's stream has written, null where none runs.
    public static SideChatNote Since(
        IReadOnlyList<ChatMessage> main, string? through, IReadOnlyList<ChatStreamMessage>? running)
    {
        var line = FailedTurns.LeftOut(main);
        var from = through is null ? 0 : (HistoryEntries.IndexOf(line, through) ?? -1) + 1;
        var answers = line.SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .GroupBy(r => r.CallId)
            .ToDictionary(g => g.Key, g => g.Last());

        // The stream keeps a turn for a while after the history holds it.
        var kept = line.SelectMany(m => new[] { m.GetSentAs(), m.MessageId }).OfType<string>().ToHashSet();
        var told = line.Skip(from).SelectMany(m => Told(m, answers))
            .Concat((running ?? [])
                .Where(m => (m.UserMessage?.CorrelationId ?? m.MessageId) is not { } name || !kept.Contains(name))
                .SelectMany(Told));
        return new SideChatNote(
            line.Count == 0 ? null : HistoryEntries.IdAt(line, line.Count - 1), Newest([.. told]), running is not null);
    }

    private static IEnumerable<string> Told(ChatMessage message, IReadOnlyDictionary<string, FunctionResultContent> answers)
    {
        if (message.Role == ChatRole.Tool || message.Role == ChatRole.System || message.IsContinuation())
        {
            return [];
        }

        var said = Transcript.TextOf(message);
        return
        [
            .. Said(message.Role == ChatRole.User ? message.GetSenderId() ?? "user" : "assistant", said, message.GetAttachments()),
            .. message.Contents.OfType<FunctionCallContent>().Select(call => Called(
                answers.TryGetValue(call.CallId, out var answer) ? ToolSteps.Call(call).Merge(ToolSteps.Result(answer)) : ToolSteps.Call(call)))
        ];
    }

    private static IEnumerable<string> Told(ChatStreamMessage message) =>
    [
        .. message.UserMessage is { } person
            ? Said(person.SenderName ?? "user", message.Content, message.Attachments)
            : Said("assistant", message.Content, null),
        .. (message.Tools ?? []).Where(step => step.Name is not null).Select(Called)
    ];

    private static IEnumerable<string> Said(string who, string? words, IReadOnlyList<AttachmentReference>? files)
    {
        var said = string.Join(' ', new[]
        {
            words?.Trim(),
            files is { Count: > 0 } ? $"[files: {string.Join(", ", files.Select(f => f.FileName))}]" : null
        }.Where(part => !string.IsNullOrEmpty(part)));
        return said.Length == 0 ? [] : [$"{who}: {said}"];
    }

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