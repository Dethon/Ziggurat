using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

public enum RewriteRefusal
{
    // The line is not what the page last saw: a turn or another page wrote to it since.
    Changed,

    // The message named is not on the line.
    NotFound,

    // A turn is running on the conversation, and would write over whatever the rewrite left.
    TurnInFlight,

    // Only a person's own message is run again: not a reply, and not a turn a service started.
    NotRerunnable
}

public abstract record RewriteOutcome;

public sealed record Rewritten(ConversationHistory Before, ConversationHistory After) : RewriteOutcome
{
    // The files the conversation held before and holds nowhere now, on its line or in a version.
    public IReadOnlyList<string> AttachmentsNoLongerHeld() => [.. Before.HeldAttachments().Except(After.HeldAttachments())];

    // What the messages taken off the line were sent under, and what the provider called them.
    public IReadOnlyList<string> NamesNoLongerOnTheLine() => [.. NamesOn(Before).Except(NamesOn(After))];

    private static IEnumerable<string> NamesOn(ConversationHistory history) =>
        history.Messages.SelectMany(m => new[] { m.GetSentAs(), m.MessageId }).OfType<string>();
}

public sealed record RewriteRefused(RewriteRefusal Reason) : RewriteOutcome;

// A change to a conversation's line a person asked for, named in the entry ids the page saw (legacy ones
// included), with the entry id of the last message the page shows: a line that moved on since is not
// rewritten from a stale view of it.
public abstract record HistoryRewrite(string? LastSeen)
{
    public const string Root = "root";

    public static RewriteOutcome Apply(ConversationHistory history, HistoryRewrite rewrite, DateTimeOffset now)
    {
        // The last message a page could have named: what the line ends on may be shown to nobody. What it was told of a
        // failure it draws with no name until it reads the line again, so the message above that will do.
        var shown = Transcript.Shown(history.Messages);
        if (rewrite.LastSeen != NameOf(shown.LastOrDefault(), history.Messages)
            && rewrite.LastSeen != NameOf(shown.LastOrDefault(m => m.Role == ChatRole.User || !m.IsFailedTurn()), history.Messages))
        {
            return new RewriteRefused(RewriteRefusal.Changed);
        }

        if (rewrite.Resolve(history.Messages) is not { } at)
        {
            return new RewriteRefused(RewriteRefusal.NotFound);
        }

        if (rewrite.Refusal(history.Messages, at) is { } refusal)
        {
            return new RewriteRefused(refusal);
        }

        var before = Stamped(history);
        var after = rewrite.Make(before, at, now);

        // What a side chat was opened with is the main chat's: no page is shown it, so none can mean to change it. What
        // it read of that one later goes with the messages it was read between, and is read again by the next.
        return Inherited(before).SequenceEqual(Inherited(after))
            ? new Rewritten(history, FailedTurnsWhole(after))
            : new RewriteRefused(RewriteRefusal.NotFound);
    }

    private static IEnumerable<string?> Inherited(ConversationHistory history) =>
        history.Messages.TakeWhile(m => m.IsInherited()).Select(m => m.GetEntryId());

    private static string? NameOf(ChatMessage? message, IReadOnlyList<ChatMessage> messages) =>
        messages.Index().LastOrDefault(x => ReferenceEquals(x.Item, message)) is { Item: not null } at
            ? HistoryEntries.IdAt(messages, at.Index)
            : null;

    // A failed turn is the person's words and what they were told instead of an answer, neither of them the
    // model's to read. A mark a rewrite left on words without that end — under a reply a version brought back,
    // or with their error deleted — would hide a message from the model that no retry can reach, so it comes
    // off; the words are then a message like any other.
    private static ConversationHistory FailedTurnsWhole(ConversationHistory history)
    {
        var messages = history.Messages;
        return history with
        {
            Messages = [.. messages.Index().Select(x =>
                x.Item.IsFailedTurn() && !FailedTurns.IsWhole(messages, x.Index) ? FailedTurns.Answered(x.Item) : x.Item)]
        };
    }

    // Where on the line the rewrite acts, as an index, before anything is stamped: a legacy name is a
    // place and a fingerprint, which only the line as the page saw it answers.
    private protected abstract int? Resolve(IReadOnlyList<ChatMessage> messages);

    private protected abstract ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now);

    // Why the message found may not be rewritten this way, where there is a reason.
    private protected virtual RewriteRefusal? Refusal(IReadOnlyList<ChatMessage> messages, int at) => null;

    // A person's own words, which is all a page may send again as its person: never a reply, and never
    // a turn a service started, which acted for whoever its delegation named.
    private protected static bool IsPersonsMessage(ChatMessage message) =>
        Transcript.StartsPersonsTurn(message)
        && message.GetConversationContext()?.OriginKind is null
        && !ServiceSenders.IsService(message.GetSenderId() ?? "")
        && message.GetResponseFormat() is null;

    // The reply's turn: from the first message after the person's to the last before the next person's.
    private protected static (int From, int To) TurnAround(IReadOnlyList<ChatMessage> messages, int at)
    {
        var from = messages.Take(at).Index().LastOrDefault(x => Transcript.StartsPersonsTurn(x.Item)) is { Item: not null } user
            ? user.Index + 1
            : 0;
        var next = messages.Index().Skip(at + 1).FirstOrDefault(x => Transcript.StartsPersonsTurn(x.Item));
        return (from, next.Item is null ? messages.Count - 1 : next.Index - 1);
    }

    // The slot after the message at an index; -1 is the root.
    private protected static string SlotAfter(IReadOnlyList<ChatMessage> messages, int index) =>
        index < 0 ? Root : messages[index].GetEntryId()!;

    private protected static int? SlotIndex(IReadOnlyList<ChatMessage> messages, string? slotEntryId) =>
        slotEntryId is null or Root ? -1 : HistoryEntries.IndexOf(messages, slotEntryId);

    private protected static Dictionary<string, SlotVersions> Copy(ConversationHistory history) =>
        new(history.Versions);

    // A line kept before entry ids gets real ones as it is first rewritten, so what is put aside can be
    // found by them again. Copies: the history read is the caller's.
    private static ConversationHistory Stamped(ConversationHistory history) =>
        history.Messages.All(m => m.GetEntryId() is not null)
            ? history
            : history with
            {
                Messages = [.. history.Messages.Select(m => m.GetEntryId() is not null ? m : WithEntryId(m))]
            };

    // A copy under a new entry id.
    private protected static ChatMessage WithEntryId(ChatMessage message, IEnumerable<AIContent>? contents = null)
    {
        var copy = message.Copied();
        copy.Contents = [.. contents ?? message.Contents];
        copy.SetEntryId(Guid.NewGuid().ToString("N"));
        return copy;
    }

    // Removes the versions kept under any entry of what leaves, and under any entry of those versions.
    private protected static void Forget(Dictionary<string, SlotVersions> versions, IEnumerable<ChatMessage> leaving)
    {
        var ids = new Queue<string>(leaving.Select(m => m.GetEntryId()).OfType<string>());
        while (ids.TryDequeue(out var id))
        {
            if (!versions.Remove(id, out var slot))
            {
                continue;
            }

            foreach (var inner in slot.Inactive.SelectMany(v => v.Messages).Select(m => m.GetEntryId()).OfType<string>())
            {
                ids.Enqueue(inner);
            }
        }
    }
}

// The line from a slot on is kept as a version of that slot, and the line ends there: what a reroll or an
// edit-and-re-run does before its turn writes the new version.
public sealed record PutAside(string? AfterEntryId, string? LastSeen) : HistoryRewrite(LastSeen)
{
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages) => SlotIndex(messages, AfterEntryId);

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now) =>
        Before(history, at + 1, now);

    // The line from an index on put aside as a version of the slot before it.
    internal static ConversationHistory Before(ConversationHistory history, int from, DateTimeOffset now)
    {
        var at = from - 1;
        var slot = SlotAfter(history.Messages, at);

        // A failed turn is replaced by its retry, never kept as a version.
        var tail = FailedTurns.LeftOut(history.Messages.Skip(at + 1));
        var versions = Copy(history);
        var existing = versions.GetValueOrDefault(slot);

        // A line from before any rewrite was made when it was said; one a rewrite made, when that was.
        var madeAt = existing?.ActiveMadeAt ?? tail.FirstOrDefault()?.GetTimestamp() ?? DateTimeOffset.MinValue;
        IReadOnlyList<HistoryVersion> inactive = tail.Count == 0
            ? existing?.Inactive ?? []
            : [.. existing?.Inactive ?? [], new HistoryVersion(madeAt, tail)];
        // A slot with nothing put aside has one version, which is no choice to draw.
        if (inactive.Count == 0)
        {
            versions.Remove(slot);
        }
        else
        {
            // What replaces the versions is made after them, whatever the clock says: a host that set
            // its clock back between a reply and its reroll dated the reply after this moment, and the
            // slot sorted the new version first.
            var latest = inactive.Max(v => v.MadeAt);
            versions[slot] = new SlotVersions(now > latest ? now : latest.AddTicks(1), inactive);
        }

        return new ConversationHistory([.. history.Messages.Take(at + 1)], versions);
    }
}

// The person's message and everything after it are kept as a version of the slot before it, and the
// line ends there: what an edit-and-re-run does before the edited words are sent as a turn.
public sealed record PutAsideFrom(string EntryId, string? LastSeen) : HistoryRewrite(LastSeen)
{
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages) => HistoryEntries.IndexOf(messages, EntryId);

    private protected override RewriteRefusal? Refusal(IReadOnlyList<ChatMessage> messages, int at) =>
        IsPersonsMessage(messages[at]) ? null : RewriteRefusal.NotRerunnable;

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now) =>
        PutAside.Before(history, at, now);
}

// A message corrected in place, no turn run: the old line from it on is kept as a version of the slot
// before it, and the line goes on from the corrected message with what followed copied under new entry
// ids (the versions further down stay with the old line, and come back with it). A reply is corrected
// as the one bubble it is drawn as: its turn's tool calls and results stay paired, what the model said
// along the way goes, and the corrected text is the turn's last assistant word.
public sealed record EditInPlace(string EntryId, string Text, string? LastSeen) : HistoryRewrite(LastSeen)
{
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages) => HistoryEntries.IndexOf(messages, EntryId);

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now)
    {
        var messages = history.Messages;
        var (from, to) = Transcript.StartsPersonsTurn(messages[at]) ? (at, at) : TurnAround(messages, at);
        var corrected = Transcript.StartsPersonsTurn(messages[at])
            ? [WithEntryId(messages[at], Replaced(messages[at].Contents))]
            : Reply(messages.Skip(from).Take(to - from + 1).ToList());
        var aside = PutAside.Before(history, from, now);
        return aside with
        {
            Messages = [.. aside.Messages, .. corrected, .. messages.Skip(to + 1).Select(m => WithEntryId(m))]
        };
    }

    private IReadOnlyList<ChatMessage> Reply(IReadOnlyList<ChatMessage> turn)
    {
        // Continue's asks go with the words they asked for: the corrected reply is one reply. The error it failed on
        // stays as it is, after it.
        turn = [.. turn.Where(m => !m.IsContinuation())];
        var last = turn.Index().LastOrDefault(x => x.Item.Role == ChatRole.Assistant && !x.Item.IsFailedTurn()).Index;
        var copies = turn.Index().Select(x => x.Item.Role != ChatRole.Assistant || x.Item.IsFailedTurn()
            ? WithEntryId(x.Item)
            : x.Index == last
                ? WithEntryId(x.Item, Replaced(x.Item.Contents))
                : WithEntryId(x.Item, Unsaid(x.Item.Contents)));
        return [.. copies.Where(m => m.Contents.Count > 0)];
    }

    private IEnumerable<AIContent> Replaced(IEnumerable<AIContent> contents) =>
        [new TextContent(Text), .. Unsaid(contents)];

    // What the model said goes; its reasoning stays beside a tool call it led to, since a provider may
    // refuse a call whose reasoning was taken away.
    private static IEnumerable<AIContent> Unsaid(IEnumerable<AIContent> contents)
    {
        var list = contents.ToList();
        var calls = list.Any(c => c is FunctionCallContent);
        return list.Where(c => c is not TextContent && (calls || c is not TextReasoningContent));
    }
}

// A reroll, before the turn that answers the person's message again: the reply after it is kept as a
// version of the slot after it, and the line ends on the message.
public sealed record PutAsideReply(string UserEntryId, string? LastSeen) : HistoryRewrite(LastSeen)
{
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages) => HistoryEntries.IndexOf(messages, UserEntryId);

    private protected override RewriteRefusal? Refusal(IReadOnlyList<ChatMessage> messages, int at) =>
        IsPersonsMessage(messages[at]) ? null : RewriteRefusal.NotRerunnable;

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now) =>
        PutAside.Before(history, at + 1, now);
}

// Before a reply is carried on from one of its earlier calls: what came after that call's round is kept as a version of
// the slot the round ends on, and the reply is left cut off there, for a Continue to pick up. EntryId is the reply's, as
// the page draws it: some providers name their calls the same in every turn.
public sealed record PutAsideAfterCall(string EntryId, string CallId, string? LastSeen) : HistoryRewrite(LastSeen)
{
    // The last result of the round, which may be kept a message to each: no model reads a call without its result.
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages)
    {
        if (HistoryEntries.IndexOf(messages, EntryId) is not { } named)
        {
            return null;
        }

        var (from, to) = TurnAround(messages, named);
        var answered = messages.Take(to + 1).ToList()
            .FindLastIndex(m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == CallId));
        return answered < from ? null : answered + messages.Skip(answered + 1).TakeWhile(m => m.Role == ChatRole.Tool).Count();
    }

    private protected override RewriteRefusal? Refusal(IReadOnlyList<ChatMessage> messages, int at) =>
        TurnAround(messages, at).From is > 0 and var from && IsPersonsMessage(messages[from - 1]) ? null : RewriteRefusal.NotRerunnable;

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now)
    {
        var aside = PutAside.Before(history, at + 1, now);
        var cutAt = Continuation.CutOffMarkOf([.. aside.Messages.Skip(TurnAround(aside.Messages, at).From)]);
        return aside with { Messages = [.. aside.Messages.Select(m => ReferenceEquals(m, cutAt) ? CutOff(m) : m)] };
    }

    private static ChatMessage CutOff(ChatMessage message)
    {
        var copy = message.Copied();
        copy.MarkInterrupted();
        return copy;
    }
}

// The slot shows another of its versions, by its place in the order a person flips through them.
public sealed record SwitchVersion(string? SlotEntryId, int Index, string? LastSeen) : HistoryRewrite(LastSeen)
{
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages) => SlotIndex(messages, SlotEntryId);

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now)
    {
        var slot = SlotAfter(history.Messages, at);
        if (!history.Versions.TryGetValue(slot, out var current)
            || Index < 0
            || current.Ordered() is not { } ordered
            || Index >= ordered.Count
            || ordered[Index] is not { } chosen)
        {
            return history;
        }

        // A failed turn is replaced, never kept as a version.
        var tail = FailedTurns.LeftOut(history.Messages.Skip(at + 1));
        IReadOnlyList<HistoryVersion> inactive =
        [
            .. current.Inactive.Where(v => !ReferenceEquals(v, chosen)),
            .. tail.Count == 0 ? [] : new[] { new HistoryVersion(current.ActiveMadeAt, tail) }
        ];
        var versions = Copy(history);
        if (inactive.Count == 0)
        {
            versions.Remove(slot);
        }
        else
        {
            versions[slot] = new SlotVersions(chosen.MadeAt, inactive);
        }

        return new ConversationHistory([.. history.Messages.Take(at + 1), .. chosen.Messages], versions);
    }
}

// A message and everything after it on the line leave it, with the versions kept further down. Where its
// slot holds other versions the newest of them is shown in its place, so deleting the version shown
// never deletes the others.
public sealed record CutFrom(string EntryId, string? LastSeen) : HistoryRewrite(LastSeen)
{
    // A reply is one bubble over its whole turn, so it is cut from the first message after the person's. What a person
    // was told of a failure is a bubble of its own, under whatever the turn had said: it goes with what failed alone.
    private protected override int? Resolve(IReadOnlyList<ChatMessage> messages) =>
        HistoryEntries.IndexOf(messages, EntryId) is not { } index ? null
        : Transcript.StartsPersonsTurn(messages[index]) ? index
        : messages[index].IsFailedTurn() ? index - messages.Take(index).Reverse().TakeWhile(IsOfAFailure).Count()
        : TurnAround(messages, index).From;

    private static bool IsOfAFailure(ChatMessage message) => message.IsFailedTurn() && !Transcript.StartsPersonsTurn(message);

    private protected override ConversationHistory Make(ConversationHistory history, int at, DateTimeOffset now)
    {
        var slot = SlotAfter(history.Messages, at - 1);
        var versions = Copy(history);
        Forget(versions, history.Messages.Skip(at));

        var kept = history.Messages.Take(at).ToList();
        if (!versions.TryGetValue(slot, out var current) || current.Inactive.Count == 0)
        {
            versions.Remove(slot);
            return new ConversationHistory(kept, versions);
        }

        var newest = current.Inactive.Index().MaxBy(x => (x.Item.MadeAt, x.Index)).Item;
        var rest = current.Inactive.Where(v => !ReferenceEquals(v, newest)).ToList();
        if (rest.Count == 0)
        {
            versions.Remove(slot);
        }
        else
        {
            versions[slot] = new SlotVersions(newest.MadeAt, rest);
        }

        return new ConversationHistory([.. kept, .. newest.Messages], versions);
    }
}