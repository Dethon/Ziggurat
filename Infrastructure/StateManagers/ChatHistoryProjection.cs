using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Infrastructure.StateManagers;

// A history drawn as the transcript a reader is shown; what is shown, counted and searched is Transcript's.
internal static class ChatHistoryProjection
{
    private static readonly IEqualityComparer<ChatMessage> _byReference = ReferenceEqualityComparer.Instance;

    // workers: what each call that ran a worker had it do (WorkerSteps.ByCall), of the runs kept under the
    // conversation.
    public static IReadOnlyList<ChatHistoryMessage> Project(
        ConversationHistory conversation, long chatId, long threadId,
        IReadOnlyDictionary<string, IReadOnlyList<WorkerStep>>? workers = null,
        IReadOnlyDictionary<string, CompactionMark>? compacted = null,
        bool outlined = false)
    {
        var messages = conversation.Messages;

        // A turn's format is on its request alone.
        var formats = new Dictionary<ChatMessage, string?>(ReferenceEqualityComparer.Instance);
        string? format = null;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                format = message.GetResponseFormat()?.Name;
            }

            formats[message] = format;
        }

        var names = new Dictionary<ChatMessage, string>(ReferenceEqualityComparer.Instance);
        foreach (var (index, message) in messages.Index())
        {
            names[message] = HistoryEntries.IdAt(messages, index);
        }

        var readable = Readable(messages);
        var drawn = readable.ToHashSet(_byReference);

        // Tool calls are hidden; the reply they lead to names them, or their last result standing for a wordless reply.
        // Those after a turn's last words are named on them, as their steps are drawn (TranscriptSteps).
        var tools = new Dictionary<ChatMessage, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
        List<string> calling = [];

        // That result goes by the id its calls streamed under, so the live page's bubble keeps its name
        // (PageConversation) and rewrites from it are not taken for stale.
        var wordlessIds = new Dictionary<ChatMessage, string?>(ReferenceEqualityComparer.Instance);
        string? callingId = null;
        ChatMessage? lastWords = null;
        void settle()
        {
            if (lastWords is not null && calling.Count > 0)
            {
                tools[lastWords] = [.. tools.GetValueOrDefault(lastWords, []).Union(calling)];
            }

            calling.Clear();
            lastWords = null;
        }

        bool saysSomething(ChatMessage m) => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(TextOf(m));
        bool standsForAWordlessReply(ChatMessage m) =>
            m.Role == ChatRole.Tool && drawn.Contains(m) && string.IsNullOrWhiteSpace(TextOf(m));
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User || (message.IsFailedTurn() && lastWords is not null))
            {
                settle();
                continue;
            }

            calling.AddRange(message.Contents.OfType<FunctionCallContent>().Select(c => BareToolName(c.Name)));
            callingId = message.Contents.OfType<FunctionCallContent>().Any() ? message.MessageId : callingId;
            if (!saysSomething(message) && !standsForAWordlessReply(message))
            {
                continue;
            }

            lastWords = message;
            if (calling.Count > 0)
            {
                tools[message] = [.. calling.Distinct()];
                calling.Clear();
                if (message.Role == ChatRole.Tool)
                {
                    wordlessIds[message] = callingId;
                }
            }
        }

        settle();

        // What followed a Continue is its turn's, cut off only where the turn last was.
        var continues = Continued(messages);
        var cutOff = Continuation.CutOff(messages);

        var steps = TranscriptSteps.Of(messages, $"{chatId}:{threadId}", workers, compacted, outlined);

        var projected = readable
            .Select(m => new ChatHistoryMessage(
                wordlessIds.GetValueOrDefault(m) ?? m.MessageId,
                m.Role == ChatRole.Tool ? ChatRole.Assistant.Value : m.Role.Value,
                TextOf(m),
                m.GetAuthorId(),
                m.GetTimestamp(),
                m.GetAttachments(),
                m.GetSenderId(),
                IsError: m.Role == ChatRole.Assistant && m.IsFailedTurn(),
                ResponseFormat: formats[m],
                EntryId: names[m],
                ToolsCalled: tools.GetValueOrDefault(m),
                Model: m.Role == ChatRole.User ? null : m.GetModel(),
                IsInterrupted: cutOff.Contains(m),
                ContinuesPrevious: continues.ContainsKey(m),
                Steps: steps.GetValueOrDefault(m)?.Before,
                StepsAfter: steps.GetValueOrDefault(m)?.After,
                StepsOutlined: outlined && steps.ContainsKey(m),
                SentAs: m.GetSentAs()))
            .ToList();

        return WithVersions(conversation, readable, projected);
    }

    // The steps of the messages named, as Project hangs them on each.
    public static IReadOnlyList<EntrySteps> StepsOf(
        IReadOnlyList<ChatMessage> messages, long chatId, long threadId, IReadOnlyList<string> entryIds,
        IReadOnlyDictionary<string, IReadOnlyList<WorkerStep>>? workers,
        IReadOnlyDictionary<string, CompactionMark>? compacted)
    {
        var asked = entryIds.ToHashSet();
        var named = messages.Index()
            .Select(x => (x.Item, Name: HistoryEntries.IdAt(messages, x.Index)))
            .Where(x => asked.Contains(x.Name))
            .ToDictionary(x => x.Item, x => x.Name, _byReference);
        return
        [
            .. TranscriptSteps.Of(messages, $"{chatId}:{threadId}", workers, compacted, only: named.ContainsKey)
                .Select(placed => new EntrySteps(named[placed.Key], placed.Value.Before, placed.Value.After))
        ];
    }

    // Bubbles, so a reply after a Continue is no extra unread. Counted of what one write appended as
    // of a whole line (the topic's count is kept by adding), so it asks nothing of what came before:
    // a Continue's answer to a message nothing had answered is not counted either.
    public static int Shown(IReadOnlyList<ChatMessage> messages)
    {
        var readable = Readable(messages).ToHashSet(_byReference);
        var continuing = false;
        return messages.Count(m =>
        {
            if (m.Role == ChatRole.User)
            {
                continuing = m.IsContinuation();
            }

            return !(continuing && m.Role == ChatRole.Assistant && !m.IsFailedTurn()) && readable.Contains(m);
        });
    }

    public static IReadOnlyList<ChatMessage> Readable(IReadOnlyList<ChatMessage> messages) =>
        Transcript.Shown(messages);

    public static string TextOf(ChatMessage message) => Transcript.TextOf(message);

    public static string Text(IEnumerable<ChatMessage> messages) =>
        string.Join(
            ' ',
            messages.Select(TextOf).Where(t => !string.IsNullOrWhiteSpace(t)));

    // Each reply that is the rest of the words before a Continue, to the first reply of its chain. Words
    // are carried on only where the Continue came right after them: after the results of calls that
    // followed them they were whole, and what the Continue says answers those results.
    private static Dictionary<ChatMessage, ChatMessage> Continued(IReadOnlyList<ChatMessage> messages)
    {
        var continued = new Dictionary<ChatMessage, ChatMessage>(ReferenceEqualityComparer.Instance);
        ChatMessage? reply = null;
        var continuing = false;
        var endsOnWords = false;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                continuing = message.IsContinuation() && reply is not null && endsOnWords;
                reply = continuing ? reply : null;
                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                endsOnWords = false;
            }

            if (message.Role != ChatRole.Assistant || string.IsNullOrWhiteSpace(TextOf(message)))
            {
                continue;
            }

            // A failed Continue's error continues nothing.
            if (message.IsFailedTurn())
            {
                continuing = false;
                continue;
            }

            if (continuing)
            {
                continued[message] = continued.GetValueOrDefault(reply!) ?? reply!;
            }

            reply = message;
            endsOnWords = true;
        }

        return continued;
    }

    // mcp__timers__timer_set is timer_set to a person.
    private static string BareToolName(string name) =>
        name.LastIndexOf("__", StringComparison.Ordinal) is var at and >= 0 ? name[(at + 2)..] : name;

    // On the first bubble after the slot; one inside a reply on that reply's own, beside the slot the reply itself is a
    // version at (VersionsWithin). A slot ending the line (a reroll stopped or failed) draws a NoReply line; one inside
    // a version put aside draws nothing.
    private static IReadOnlyList<ChatHistoryMessage> WithVersions(
        ConversationHistory conversation, IReadOnlyList<ChatMessage> readable, List<ChatHistoryMessage> projected)
    {
        var messages = conversation.Messages;
        var shown = readable.Index().ToDictionary(x => x.Item, x => x.Index, _byReference);
        var slots = conversation.Versions.Keys
            .Select(slot => (Slot: slot, At: slot == HistoryRewrite.Root ? -1 : HistoryEntries.IndexOf(messages, slot)))
            .Where(s => s.At is not null)
            .OrderBy(s => s.At);
        ChatHistoryMessage? noReply = null;
        foreach (var (slot, after) in slots)
        {
            if (after is not { } at || conversation.PositionAt(slot) is not { } position)
            {
                continue;
            }

            var versions = new MessageVersions(slot, position.Index, position.Count);
            if (BubbleBranchedAt(conversation, slot, at, shown.ContainsKey) is { } reply)
            {
                var bubble = projected[shown[reply]];
                projected[shown[reply]] = bubble with { VersionsWithin = [.. bubble.VersionsWithin ?? [], versions] };
            }
            else if (messages.Skip(at + 1).FirstOrDefault(shown.ContainsKey) is { } first)
            {
                projected[shown[first]] = projected[shown[first]] with { Versions = versions };
            }
            else if (at + 1 == messages.Count)
            {
                noReply = new ChatHistoryMessage(
                    null, ChatRole.Assistant.Value, "", null, null, Versions: versions, NoReply: true);
            }
        }

        return noReply is null ? projected : [.. projected, noReply];
    }

    // The bubble of the reply a slot branches inside (PutAsideAfterCall): where the reply goes on, or its last before the
    // slot where it does not. None for a slot between turns, whose versions each begin with a message somebody said.
    private static ChatMessage? BubbleBranchedAt(
        ConversationHistory conversation, string slot, int at, Func<ChatMessage, bool> isShown)
    {
        var messages = conversation.Messages;
        var begins = messages.ElementAtOrDefault(at + 1) ?? conversation.Versions[slot].Inactive[^1].Messages[0];
        if (at < 0 || Transcript.StartsPersonsTurn(messages[at]) || Transcript.StartsPersonsTurn(begins))
        {
            return null;
        }

        bool isOfTheTurn(ChatMessage m) => !Transcript.StartsPersonsTurn(m);
        bool isTheReplys(ChatMessage m) => isShown(m) && !m.IsFailedTurn();
        return messages.Skip(at + 1).TakeWhile(isOfTheTurn).FirstOrDefault(isTheReplys)
               ?? messages.Take(at + 1).Reverse().TakeWhile(isOfTheTurn).FirstOrDefault(isTheReplys);
    }
}