using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Infrastructure.StateManagers;

// A conversation's history drawn as the transcript a reader is shown. The same set is what a badge counts
// and what a conversation is searched by, so unread never says more than the transcript shows.
internal static class ChatHistoryProjection
{
    private static readonly IEqualityComparer<ChatMessage> _byReference = ReferenceEqualityComparer.Instance;

    public static IReadOnlyList<ChatHistoryMessage> Project(ConversationHistory conversation, long chatId, long threadId)
    {
        var messages = conversation.Messages;

        // A turn's format is on its request alone; the answers until the next request are its.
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

        // A turn's tool calls are hidden; the reply they lead to names them, and so does the last of their
        // results when it stands for a reply that said nothing.
        var tools = new Dictionary<ChatMessage, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
        List<string> calling = [];

        // Such a reply goes by the id its calls streamed under, so the page that drew them as they ran names
        // its bubble from this one (EntryIdNaming) and rewrites from it are not taken for stale.
        var wordlessIds = new Dictionary<ChatMessage, string?>(ReferenceEqualityComparer.Instance);
        string? callingId = null;
        bool saysSomething(ChatMessage m) => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(TextOf(m));
        bool standsForAWordlessReply(ChatMessage m) =>
            m.Role == ChatRole.Tool && drawn.Contains(m) && string.IsNullOrWhiteSpace(TextOf(m));
        foreach (var message in messages)
        {
            calling.AddRange(message.Contents.OfType<FunctionCallContent>().Select(c => BareToolName(c.Name)));
            callingId = message.Contents.OfType<FunctionCallContent>().Any() ? message.MessageId : callingId;
            if (message.Role == ChatRole.User)
            {
                calling.Clear();
            }
            else if (calling.Count > 0 && (saysSomething(message) || standsForAWordlessReply(message)))
            {
                tools[message] = [.. calling.Distinct()];
                calling.Clear();
                if (message.Role == ChatRole.Tool)
                {
                    wordlessIds[message] = callingId;
                }
            }
        }

        // A continued reply is one reply: what followed a Continue is drawn as the rest of the reply it
        // continues (ContinuesPrevious), which is cut off only if the last of it was.
        var continues = Continued(messages);
        var rest = continues
            .GroupBy(x => x.Value, x => x.Key, _byReference)
            .ToDictionary(g => g.Key, g => g.ToList(), _byReference);

        var steps = TranscriptSteps.Of(messages, $"{chatId}:{threadId}");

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
                IsInterrupted: m.IsInterrupted() && !rest.ContainsKey(m)
                               && !(continues.TryGetValue(m, out var root) && !ReferenceEquals(rest[root][^1], m)),
                ContinuesPrevious: continues.ContainsKey(m),
                Steps: steps.GetValueOrDefault(m)?.Before,
                StepsAfter: steps.GetValueOrDefault(m)?.After))
            .ToList();

        return WithVersions(conversation, readable, projected);
    }

    // How many bubbles messages make: what a reader is shown, a reply after a Continue being the rest of the
    // one before it rather than one more.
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

    // Role alone is not the test: a tool-using turn persists assistant-role function calls with nothing to
    // render, a message carrying only files must survive reload, and a call the person turned down reads as
    // a line of the reply (the turn ends on it with no text).
    public static IReadOnlyList<ChatMessage> Readable(IReadOnlyList<ChatMessage> messages) =>
        Transcript.Shown(messages);

    public static string TextOf(ChatMessage message) => Transcript.TextOf(message);

    public static string Text(IEnumerable<ChatMessage> messages) =>
        string.Join(
            ' ',
            messages.Select(TextOf).Where(t => !string.IsNullOrWhiteSpace(t)));

    // Each reply read after a Continue, to the reply it continues (the first of a chain of continues).
    private static Dictionary<ChatMessage, ChatMessage> Continued(IReadOnlyList<ChatMessage> messages)
    {
        var continued = new Dictionary<ChatMessage, ChatMessage>(ReferenceEqualityComparer.Instance);
        ChatMessage? reply = null;
        var continuing = false;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                continuing = message.IsContinuation() && reply is not null;
                reply = continuing ? reply : null;
                continue;
            }

            if (message.Role != ChatRole.Assistant || string.IsNullOrWhiteSpace(TextOf(message)))
            {
                continue;
            }

            // A failed Continue's error is the error it is, and carries nothing on.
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
        }

        return continued;
    }

    // mcp__timers__timer_set is timer_set to a person.
    private static string BareToolName(string name) =>
        name.LastIndexOf("__", StringComparison.Ordinal) is var at and >= 0 ? name[(at + 2)..] : name;

    // Each slot's versions on the first bubble after it, the one a person flips. A slot ending the line with
    // nothing after it (a reroll stopped or failed) is drawn as a line saying so, carrying them. A slot inside
    // a version put aside is not on the line, and draws nothing.
    private static IReadOnlyList<ChatHistoryMessage> WithVersions(
        ConversationHistory conversation, IReadOnlyList<ChatMessage> readable, List<ChatHistoryMessage> projected)
    {
        var messages = conversation.Messages;
        var shown = readable.Index().ToDictionary(x => x.Item, x => x.Index, _byReference);
        ChatHistoryMessage? noReply = null;
        foreach (var slot in conversation.Versions.Keys)
        {
            var after = slot == HistoryRewrite.Root ? -1 : HistoryEntries.IndexOf(messages, slot);
            if (after is not { } at || conversation.PositionAt(slot) is not { } position)
            {
                continue;
            }

            var versions = new MessageVersions(slot, position.Index, position.Count);
            if (messages.Skip(at + 1).FirstOrDefault(shown.ContainsKey) is { } first)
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
}