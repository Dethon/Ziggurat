using WebChat.Client.Models;

namespace WebChat.Client.State.Messages;

// The page's copy of one conversation, and the one answer to "is this the message the page shows
// already?", to where a new one goes, and to whether what arrived replaces what is shown or goes on from it.
//
// A message has no one name that every source knows, so it is known by the best name its source has. These
// stay apart, each with what makes it needed:
// - a reply off a wire, by the id its provider groups it by (MessageId): the agent gives an entry id only as
//   it keeps the turn, and a reply being written has none;
// - a person's message this page sent, by the id it was sent with (CorrelationId): the same words sent again
//   are another message;
// - a person's message loaded with the history, by who sent it and its words: the history keeps no send's id;
// - a call, by its own id and how far it had got: a kept turn holds its calls under the reply they led to,
//   and the stream under the message that made them;
// - a kept message, by its entry id.
public sealed partial record PageConversation
{
    private enum Source
    {
        Nothing,
        WrittenHere,
        TheDevice,
        TheHub
    }

    public static PageConversation Nothing { get; } = new();

    private PageConversation()
    {
    }

    private Source From { get; init; }

    public IReadOnlyList<ChatMessageModel> Messages { get; private init; } = [];

    // Counts whatever takes a message away or draws the conversation again: a history read is only put in
    // whole (missed turns and all) when nothing like that happened since it was asked for, or a read from
    // before a delete would put back what the person just removed.
    public long Revision { get; private init; }

    // The page shows the conversation, however little of it. A new one it holds nothing of is drawn empty.
    public bool IsDrawn => From is not Source.Nothing;

    public bool IsLoaded => From is Source.TheHub;

    // What the page shows was kept by this device on the last visit, and is as old as that.
    public bool IsTheDevicesCopy => From is Source.TheDevice;

    // The page needs no read of the hub to go on from what it shows. The device's copy is on screen and is
    // not that: a resume that built on it would pass it off as read.
    public bool IsHeld => IsDrawn && !IsTheDevicesCopy;

    public bool Shows(string? messageId) => Bubble(messageId) is not null;

    private ChatMessageModel? Bubble(string? messageId) =>
        messageId is null ? null : Messages.LastOrDefault(m => m.MessageId == messageId);

    public PageConversation Take(ConversationArrival arrival) => arrival switch
    {
        MessagesLoaded a => this with { From = Source.TheHub, Messages = a.Messages, Revision = Revision + 1 },
        ConversationRestored a => IsDrawn ? this : this with { From = Source.TheDevice, Messages = a.Messages },
        AddMessage a => Shows(a.StreamMessageId) ? this : Showing([.. Messages, a.Message]),
        AddMessageUnder a => AddedUnder(a),
        UpdateMessage a => Bubble(a.MessageId) is { } bubble ? Showing(Replaced(bubble, a.Message)) : this,
        EntryIdsLearned a => IsDrawn ? Showing(Named(a)) : this,
        StepsWanted a => WithOutlined(a.EntryIds, m => m.StepsUnread ? m with { StepsUnread = false } : m),
        StepsRead a => WithOutlined(a.Asked, m => a.Steps.FirstOrDefault(s => s.EntryId == m.EntryId) is { } read
            ? m with { Steps = read.Steps, StepsAfter = read.StepsAfter, StepsOutlined = false, StepsUnread = false }
            : m with { StepsUnread = true }),
        TakeOffSentMessages a => TakenBackTo(Messages.Where(m =>
            m is not { Role: "user", CorrelationId: { } sentAs } || !a.CorrelationIds.Contains(sentAs))),
        RemoveTrailingErrors => TakenBackTo(Messages.Reverse().SkipWhile(m => m.IsError).Reverse()),
        RemoveLastMessage => TakenBackTo(Messages.SkipLast(1)),
        ClearMessages => IsDrawn ? Nothing with { Revision = Revision + 1 } : this,
        _ => throw new ArgumentOutOfRangeException(nameof(arrival), arrival.GetType().Name, "Nothing here says how it is drawn.")
    };

    private PageConversation Showing(IReadOnlyList<ChatMessageModel> messages) => this with
    {
        From = IsDrawn ? From : Source.WrittenHere,
        Messages = messages
    };

    private PageConversation TakenBackTo(IEnumerable<ChatMessageModel> left) =>
        left.ToList() is var messages && messages.Count == Messages.Count
            ? this
            : this with { Messages = messages, Revision = Revision + 1 };

    private IReadOnlyList<ChatMessageModel> Replaced(ChatMessageModel shown, ChatMessageModel by) =>
        [.. Messages.Select(m => ReferenceEquals(m, shown) ? by : m)];

    private PageConversation AddedUnder(AddMessageUnder a)
    {
        var shown = Messages.ToList();
        var sent = shown.FindLastIndex(m => m.CorrelationId == a.CorrelationId);
        return sent < 0
            ? Showing([.. Messages, a.Message])
            : Showing([.. Messages.Take(sent + 1), a.Message, .. Messages.Skip(sent + 1)]);
    }

    // The messages named that are still outlined; the conversation as it was when none of them changes, since
    // a group waiting for its steps asks at every draw.
    private PageConversation WithOutlined(IReadOnlyList<string> entryIds, Func<ChatMessageModel, ChatMessageModel> change)
    {
        var changed = Messages
            .Select(m => m is { StepsOutlined: true, EntryId: { } id } && entryIds.Contains(id) ? change(m) : m)
            .ToList();
        return changed.Zip(Messages).All(pair => ReferenceEquals(pair.First, pair.Second)) ? this : Showing(changed);
    }
}