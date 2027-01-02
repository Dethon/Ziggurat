using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Prompts;

// What persistent mode asks, as a conversation worked in it is sent it: one user-role message ahead
// of the message the mode began with, one line ahead of the first message after it that says it is
// over, and one ahead of each message in it that reached work in progress (ReachedWork). Written onto
// the copy that goes to the wire and never stored.
//
// Not the instructions: the effort is picked message by message, so one turn of a conversation is
// persistent and the next may not be, while the instructions are the cached prefix of every request.
//
// Where the mode began, not beside each turn worked in it, which is how Codex's harness says it (its
// `persistent_mode` section: once, replaced or retired by a later message, never repeated). Beside
// each turn the note moved with every follow-up and every steer, so the request no longer began with
// what the provider had cached and the whole turn before was sent to it again as new: the longer the
// turn worked, the more a single word after it cost. Here each note stands where a turn's own
// message says the mode changed, and stays there for as long as that message is read: a turn
// summarised midway keeps its message after the summary (CompactedConversation), and the rules with
// it. A message `/compact`'s summary stands for is no longer read, nor one the window cut: the next
// message of the mode is then the first that says so, and is told the rules ahead of itself.
//
// A turn's message is one the agent kept its model on (McpAgent), with the effort beside it where
// that goes by name. The caller says which of them were worked persistently: that is an effort and a
// model that takes it, which the chat client alone knows (OpenRouterChatClient). A user-role message
// with no model is the host's own (a spoken turn's rules, a summary standing for what it covers) and
// is passed over, as is the ask for a summary, which the host answers.
public static class PersistentTurnNote
{
    public static readonly string Lead = PersistentPrompt.Lead;

    public static readonly string Ended = PersistentPrompt.Ended;

    public static readonly string MidWork = PersistentPrompt.MidWork;

    private static readonly string _began = $"{Lead}\n\n{PersistentPrompt.Instructions}";

    public static IReadOnlyList<ChatMessage> AsSent(IReadOnlyList<ChatMessage> messages, Func<ChatMessage, bool> workedPersistently)
    {
        var asked = messages.Index()
            .Where(x => IsOfATurn(x.Item))
            .Select(x => (x.Index, Message: x.Item, Persistent: workedPersistently(x.Item)))
            .ToList();
        var notes = asked
            .Zip(
                asked.Select(a => (From: a.Index + 1, a.Persistent)).Prepend((From: 0, Persistent: false)),
                (a, before) => (a.Message, Texts: NotesAheadOf(a.Message, a.Persistent, before.Persistent, messages.Take(before.From..a.Index))))
            .Where(a => a.Texts.Count > 0)
            .ToDictionary(a => a.Message, a => a.Texts, (IEqualityComparer<ChatMessage>)ReferenceEqualityComparer.Instance);

        return notes.Count == 0
            ? messages
            : [.. messages.SelectMany(m => notes.GetValueOrDefault(m, []).Select(text => new ChatMessage(ChatRole.User, text)).Append(m))];
    }

    private static IReadOnlyList<string> NotesAheadOf(
        ChatMessage message, bool persistent, bool persistentBefore, IEnumerable<ChatMessage> sinceTheOneBefore) =>
    [
        .. persistent == persistentBefore ? Array.Empty<string>() : [persistent ? _began : Ended],
        .. persistent && !message.IsContinuation() && ReachedWork(sinceTheOneBefore) ? [MidWork] : Array.Empty<string>()
    ];

    // Whether the turn before a message was still at work: a steer ends it as its tool call returns, so the last
    // thing it left is that call's answer. One that was stopped, or failed, is marked as cut off.
    private static bool ReachedWork(IEnumerable<ChatMessage> sinceTheOneBefore)
    {
        // A user-role message here is a note of the host's own (IsOfATurn).
        var left = sinceTheOneBefore.Where(m => m.Role != ChatRole.User).ToList();
        return left is [.., var last] && last.Role == ChatRole.Tool && !left.Any(m => m.IsInterrupted());
    }

    private static bool IsOfATurn(ChatMessage message) =>
        message.Role == ChatRole.User && message.GetModel() is not null && !message.IsCompaction();
}