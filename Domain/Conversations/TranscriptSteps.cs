using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What each turn did on its way to its words — its reasoning, and every tool call with its answer — hung
// on the messages a reader is shown (Transcript.Shown), which a page draws, counts and rewrites by: a
// turn's calls are kept as messages of their own, but those are no messages to a reader. A step goes on
// the next words of its turn (Before), and what came after a turn's last words (cut by a steer or a stop
// before it spoke again) on those words (After). The steps of a turn with no words at all go on the
// result that stands for its reply. A call's answer is found by its id anywhere in the line, so a call
// is one step however its result was stored.
public static class TranscriptSteps
{
    private static readonly IEqualityComparer<ChatMessage> _byReference = ReferenceEqualityComparer.Instance;

    public sealed record Placed(IReadOnlyList<TurnStep>? Before, IReadOnlyList<TurnStep>? After);

    // The conversation names the copies a chat keeps of the pictures a call showed the model (ToolImages);
    // read without one, a call names none. A call that ran a worker is drawn with what the worker did for it
    // (WorkerSteps.ByCall, of the runs the conversation keeps); handed none, every call is drawn bare.
    // A call the conversation was summarised after says so (ConversationCompaction.Marks), as it did
    // while its turn streamed; a mark whose call the line no longer holds is nobody's. So does one the turn
    // went on past an error after (ErrorsAfter).
    public static IReadOnlyDictionary<ChatMessage, Placed> Of(
        IReadOnlyList<ChatMessage> line, string? conversationId = null,
        IReadOnlyDictionary<string, IReadOnlyList<WorkerStep>>? workers = null,
        IReadOnlyDictionary<string, CompactionMark>? compacted = null)
    {
        var shown = Transcript.Shown(line).ToHashSet(_byReference);
        var answers = line.SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .GroupBy(r => r.CallId)
            .ToDictionary(g => g.Key, g => Answered(g.Last(), conversationId));

        var errors = ErrorsAfter(line);

        var before = new Dictionary<ChatMessage, IReadOnlyList<TurnStep>>(_byReference);
        var after = new Dictionary<ChatMessage, IReadOnlyList<TurnStep>>(_byReference);
        List<TurnStep> pending = [];
        ChatMessage? lastWords = null;

        void settle()
        {
            if (pending.Count > 0 && lastWords is not null)
            {
                after[lastWords] = [.. pending];
            }

            pending = [];
            lastWords = null;
        }

        foreach (var message in line)
        {
            if (message.Role == ChatRole.User)
            {
                settle();
                continue;
            }

            if (ReasoningOf(message) is { } reasoning)
            {
                pending.Add(new TurnStep(Reasoning: reasoning));
            }

            var calls = message.Contents.OfType<FunctionCallContent>()
                .Select(call => answers.TryGetValue(call.CallId, out var answer)
                    ? ToolSteps.Call(call).Merge(answer)
                    : ToolSteps.Call(call))
                .Select(step => workers?.GetValueOrDefault(step.CallId) is { Count: > 0 } did ? step with { Steps = did } : step)
                .Select(step => new TurnStep(Tool: step with
                {
                    Compacted = compacted?.GetValueOrDefault(step.CallId),
                    ErrorsAfter = errors.GetValueOrDefault(step.CallId)
                }))
                .ToList();

            if (shown.Contains(message))
            {
                if (pending.Count > 0)
                {
                    before[message] = [.. pending];
                }

                pending = [];
                lastWords = message;
            }

            pending.AddRange(calls);
        }

        settle();
        return before.Keys.Concat(after.Keys)
            .Distinct(_byReference)
            .ToDictionary(
                m => m,
                m => new Placed(before.GetValueOrDefault(m), after.GetValueOrDefault(m)),
                _byReference);
    }

    // The errors a line holds, by the call each came after: the last its turn had made. One of a turn that had
    // made none is nobody's, and a turn's own error is the words of a message, not one of these.
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ErrorsAfter(IReadOnlyList<ChatMessage> line)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        string? lastCall = null;

        // A loop: an error is read against the calls before it.
        foreach (var message in line)
        {
            lastCall = Transcript.StartsPersonsTurn(message) ? null : lastCall;
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    lastCall = call.CallId;
                }
                else if (content is ErrorContent { Message.Length: > 0 } error && lastCall is not null)
                {
                    errors[lastCall] = [.. errors.GetValueOrDefault(lastCall, []).Union([error.Message])];
                }
            }
        }

        return errors;
    }

    private static ToolCallStep Answered(FunctionResultContent result, string? conversationId) =>
        conversationId is null
            ? ToolSteps.Result(result)
            : ToolSteps.Result(result) with
            {
                Images = References(ToolImages.Of(result, conversationId)),
                Shown = References(ToolImages.ForThePerson(result, conversationId))
            };

    private static IReadOnlyList<AttachmentReference>? References(IReadOnlyList<ToolImages.Shown> files) =>
        files.Count > 0 ? [.. files.Select(f => f.Reference)] : null;

    // A provider streams reasoning a token at a time, kept as one part each.
    private static string? ReasoningOf(ChatMessage message)
    {
        if (message.Role != ChatRole.Assistant)
        {
            return null;
        }

        var text = string.Concat(message.Contents.OfType<TextReasoningContent>().Select(r => r.Text));
        return string.IsNullOrWhiteSpace(text) ? null : ToolSteps.Reasoning(text);
    }
}