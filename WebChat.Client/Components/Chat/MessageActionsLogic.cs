using WebChat.Client.Models;

namespace WebChat.Client.Components.Chat;

public enum MessageActionKind
{
    Continue,
    Reroll,
    RerollWith,
    Edit,
    Fork,
    Delete
}

// What the page knows about the topic a bubble is in: whether a reply is being written to it, and
// whether this person may rewrite it (StoredTopic.MayRewrite).
// IsLastReply: the bubble is the conversation's last reply to a person, the one a reroll answers again.
// IsLast: it is the conversation's last bubble, which Continue carries on. MayContinue: this person may
// write in the topic (StoredTopic.MayContinue), which Continue is.
public sealed record MessageActionContext(
    bool Streaming, bool MayRewrite, bool IsLastReply = false, bool IsLast = false, bool MayContinue = false);

// The actions a bubble's menu offers. None while a reply streams, since the hub refuses every rewrite
// then, and none for a message not stored yet, which has no entry id to name it by.
public static class MessageActionsLogic
{
    public static IReadOnlyList<MessageActionKind> For(ChatMessageModel message, MessageActionContext context) =>
        context.Streaming || message.EntryId is null
            ? []
            : [.. Rewrites(message, context).Order()];

    private static IEnumerable<MessageActionKind> RewritesOf(ChatMessageModel message, MessageActionContext context)
    {
        if (!context.MayRewrite)
        {
            yield break;
        }

        // A failed reply has its Retry, which replaces it rather than keeping it as a version.
        if (context.IsLastReply && message is { Role: "assistant", IsError: false })
        {
            yield return MessageActionKind.Reroll;
            yield return MessageActionKind.RerollWith;
        }

        if (!message.IsError && (message.Role == "user" || !string.IsNullOrEmpty(message.Content)))
        {
            yield return MessageActionKind.Edit;
        }

        yield return MessageActionKind.Delete;
    }

    // Forking reads the conversation and writes nothing of it, so whoever sees a topic may. Continue is a
    // message like any other, for whoever may write.
    private static IEnumerable<MessageActionKind> Rewrites(ChatMessageModel message, MessageActionContext context) =>
    [
        .. RewritesOf(message, context),
        MessageActionKind.Fork,
        .. context is { IsLast: true, MayContinue: true } && IsCutOff(message)
            ? [MessageActionKind.Continue]
            : Array.Empty<MessageActionKind>()
    ];

    // Whether the conversation these rows draw (TurnLayout.Rows) ends on a turn that was cut off,
    // which Continue carries on: from its row's menu, by its word in the composer, and as the Retry
    // of a Continue that failed or of a turn that failed after it said something.
    public static bool EndsCutOff(IReadOnlyList<ChatMessageModel> rows) => End(rows) is var end and >= 0 && IsCutOff(rows[end]);

    // The row the conversation ends on, or -1: past a stopped reroll's "No reply" line, which is no
    // turn of its own, and past what a stopped turn drew and did not keep (a call that never
    // finished), which stays on the page until the conversation is read again.
    public static int End(IReadOnlyList<ChatMessageModel> rows) =>
        rows.Count - 1 - rows.Reverse().TakeWhile(row => row.NoReply || row is { Role: "assistant", EntryId: null, IsError: false, IsInterrupted: false }).Count();

    // Whether, past the errors drawn last, the conversation ends on what a reply drew that the history has
    // not named yet: kept or not, cut off or not, the page cannot say until it reads the history again.
    public static bool EndsUnnamed(IReadOnlyList<ChatMessageModel> rows)
    {
        var drawn = rows.Reverse().SkipWhile(row => row.IsError).Reverse().ToList();
        return drawn.Skip(End(drawn) + 1).Any(row => !row.NoReply);
    }

    // The history's word for where a turn was cut off (ChatHistoryMessage.IsInterrupted): the reply,
    // or the person's own message when nothing of the turn was kept. Never a turn a service began,
    // which is nobody's to carry on from here.
    private static bool IsCutOff(ChatMessageModel row) =>
        row is { IsInterrupted: true, IsError: false, NoReply: false } && ServiceNotice.Of(row) is null;

    // What running the message at an index again may do again: every tool a reply from there on called.
    public static IReadOnlyList<string> ToolsFrom(IReadOnlyList<ChatMessageModel> messages, int index) =>
        [.. messages.Skip(index).SelectMany(m => m.ToolsCalled ?? []).Distinct()];

    // Whether going on from a call of the reply at an index is asked about first: a tool ran after it, which nothing
    // undoes, or the conversation went on past the reply, and all of that leaves the page.
    public static bool AsksBeforeGoingOnFrom(IReadOnlyList<ChatMessageModel> rows, int index, string callId) =>
        (rows[index].Activity ?? []).SkipWhile(s => s.Tool?.CallId != callId).Skip(1).Any(s => s.Kind == ActivityKind.Tool)
        || rows.Skip(index + 1).Any(row => row.Role == "user" || row.ToolsCalled is { Count: > 0 });

    // Retry on a failure: the last bubble's, as it always was (RetryLastMessage), or a refusal drawn right
    // under the reader's own message wherever it sits now — another member's turn may have been drawn
    // after it, and it is still that message's. Never while a reply streams.
    public static bool OffersRetry(IReadOnlyList<ChatMessageModel> messages, int index, bool streaming, string? me) =>
        !streaming && messages[index].IsError && (index == messages.Count - 1 || RetriedAt(messages, index, me) is not null);

    // The reader's own message a refusal at index refused, which its Retry sends again; none for anyone
    // else's, which is theirs to send.
    public static ChatMessageModel? RetriedAt(IReadOnlyList<ChatMessageModel> messages, int index, string? me) =>
        index > 0 && me is not null && messages[index] is { IsError: true }
        && messages[index - 1] is { Role: "user" } refused && refused.SenderId == me
            ? refused
            : null;
}