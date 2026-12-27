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

    // This page's own sends it did not draw as they were sent (MessageQueued): the stream brings them.
    private IReadOnlySet<string> Queued { get; init; } = new HashSet<string>();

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

    public IReadOnlySet<string> EntryIds => Messages.Select(m => m.EntryId).OfType<string>().ToHashSet();

    // Every name each of its messages goes by.
    public IReadOnlySet<string> Names => Messages.SelectMany(NamesOf).ToHashSet();

    private static IEnumerable<string> NamesOf(ChatMessageModel message) =>
        new[] { message.EntryId, message.MessageId, message.CorrelationId }.OfType<string>();

    public bool Shows(string? messageId) => PlaceOf(Messages, messageId) >= 0;

    public ChatMessageModel? Shown(string? messageId) => Messages.ElementAtOrDefault(PlaceOf(Messages, messageId));

    // How far back a page is looked through for a message a stream carried: a stream carries only
    // the turns sent while it ran, and the persisted history ends with them.
    private const int ShownWindow = 4;

    // The stream's copy of a message the page drew when it was sent, or loaded with the history, is not a new one.
    public bool ShowsPersonsMessage(ChatMessageModel said) => PlaceOfPersons(Messages, said) >= 0;

    // A message drawn from a send carries that send's id, so it is the one shown exactly when the ids match —
    // the same words sent again ("ok", twice) are a message of their own. One kept before sends were named carries
    // none, and is matched by who sent it and its words among the page's last few, past the place after which
    // it can be. One this page queued is known by its own id alone, the same words loaded with the history being
    // an earlier message, unless the history holds its turn (isKept).
    private int PlaceOfPersons(
        IReadOnlyList<ChatMessageModel> page, ChatMessageModel said, int after = -1, bool isKept = false)
    {
        var sentAs = said.CorrelationId is { } id ? Places(page, m => m.CorrelationId == id).LastOrDefault(-1) : -1;
        return sentAs >= 0 || (!isKept && said.CorrelationId is { } mine && Queued.Contains(mine))
            ? sentAs
            : Places(page, m => m.Role == "user")
                .Where(at => at > after)
                .TakeLast(ShownWindow)
                .LastOrDefault(at => (page[at].CorrelationId is null || said.CorrelationId is null)
                                     && page[at].Content == said.Content
                                     && (page[at].SenderId == said.SenderId || page[at].SenderId is null || said.SenderId is null), -1);
    }

    private static int PlaceOf(IReadOnlyList<ChatMessageModel> page, string? messageId) =>
        string.IsNullOrEmpty(messageId) ? -1 : Places(page, m => m.MessageId == messageId).LastOrDefault(-1);

    private static IEnumerable<int> Places(IReadOnlyList<ChatMessageModel> page, Func<ChatMessageModel, bool> of) =>
        Enumerable.Range(0, page.Count).Where(at => of(page[at]));

    public PageConversation Take(ConversationArrival arrival) => arrival switch
    {
        MessagesLoaded a => this with { From = Source.TheHub, Messages = a.Messages, Revision = Revision + 1 },
        ConversationReadAgain a => IsHeld
            ? this with { From = Source.TheHub, Messages = ReadAgain(a), Revision = Revision + 1 }
            : this,
        ConversationRestored a => IsDrawn ? this : this with { From = Source.TheDevice, Messages = a.Messages },
        ReplyResumed a => this with { From = Source.TheHub, Messages = TakenUp(a).Messages, Revision = Revision + 1 },
        ReplyWritten a => Written(a),
        PersonsMessageStreamed a => ShowsPersonsMessage(a.Message) ? this : Showing([.. Messages, a.Message]),
        // The stream may have brought it first, to a page that named it queued and was answered that it started.
        MessageSent a => Messages.Any(m => m.CorrelationId == a.SentAs) ? this : Showing([.. Messages, a.Message]),
        MessageQueued a => this with { Queued = new HashSet<string>(Queued) { a.SentAs } },
        ReplyFailed a => Failed(a),
        EntryIdsLearned a => IsDrawn ? Showing(Named(a)) : this,
        StepsWanted a => WithOutlined(a.EntryIds, m => m.StepsUnread ? m with { StepsUnread = false } : m),
        StepsRead a => WithOutlined(a.Asked, m => a.Steps.FirstOrDefault(s => s.EntryId == m.EntryId) is { } read
            ? m with { Steps = read.Steps, StepsAfter = read.StepsAfter, StepsOutlined = false, StepsUnread = false }
            : m with { StepsUnread = true }),
        TakeOffSentMessages a => TakenBackTo(Messages.Where(m =>
            m is not { Role: "user", CorrelationId: { } sentAs } || !a.CorrelationIds.Contains(sentAs))),
        RemoveTrailingErrors => TakenBackTo(Messages.Reverse().SkipWhile(m => m.IsError).Reverse()),
        RemoveLastMessage => TakenBackTo(Messages.SkipLast(1)),
        ClearMessages => IsDrawn ? Nothing with { Queued = Queued, Revision = Revision + 1 } : this,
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

    // A reply's message is one bubble however often the stream comes back to it: a call's answer comes under
    // an id of its own between two of the model's messages, every round's under the same one, and a person's
    // message drawn in the middle of a message closes its bubble off and not the message. One the history brought
    // before its wire did is whole and named already, its calls among its steps: only a call it does not know is new.
    private PageConversation Written(ReplyWritten a)
    {
        var at = PlaceOf(Messages, a.Piece.MessageId);
        if (at < 0)
        {
            return a.Piece.HasContent ? Showing([.. Messages, a.Piece]) : this;
        }

        var shown = Messages[at];
        var bubble = shown.Then(shown.IsKept ? KnownSteps.Of([shown]).Without(a.Piece) : a.Piece);
        return bubble.SaysMoreThan(shown)
            ? Showing([.. Messages.Take(at), bubble, .. Messages.Skip(at + 1)])
            : this;
    }

    // At the end, and said once there.
    private PageConversation Failed(ReplyFailed a) =>
        Messages.LastOrDefault() is { IsError: true } last && last.Content == a.Error
            ? this
            : Showing(
            [
                .. Messages,
                new ChatMessageModel { Role = "assistant", Content = a.Error, IsError = true, Timestamp = a.At }
            ]);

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