using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

// A notification stayed in the phone's tray after its conversation was read, to be swiped away by hand.
// It goes once what it told of has been seen: whatever it was when its conversation is on screen, and a
// finished reply's when the hub's list says the conversation is read, wherever that was.
public sealed class ShownNotificationsEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topics;
    private readonly FakeShownNotifications _shown = new();
    private readonly ShownNotificationsEffect _effect;

    public ShownNotificationsEffectTests()
    {
        _topics = new TopicsStore(_dispatcher);
        _effect = new ShownNotificationsEffect(
            _dispatcher, _topics, _shown, new RecordingLogger<ShownNotificationsEffect>());
    }

    public void Dispose()
    {
        _effect.Dispose();
        _topics.Dispose();
    }

    [Fact]
    public void AConversationOpened_TakesItsNotificationWhateverItToldOf()
    {
        _dispatcher.Dispatch(new SelectTopic("t1"));

        _shown.Closed.ShouldBe(["any t1"]);
    }

    // Leaving a conversation for a new one opens nothing.
    [Fact]
    public void NoConversationOpened_TakesNothing()
    {
        _dispatcher.Dispatch(new SelectTopic(null));

        _shown.Closed.ShouldBeEmpty();
    }

    // A phone woken on the conversation it slept on opens nothing, and that conversation's reply is on screen.
    [Fact]
    public void ThePageSeenAgain_TakesTheNotificationOfTheConversationItShows()
    {
        _dispatcher.Dispatch(new TopicsLoaded([Topic("t1", held: 4, read: 2)]));
        _dispatcher.Dispatch(new SelectTopic("t1"));

        _dispatcher.Dispatch(new PageVisible());

        _shown.Closed.ShouldBe(["any t1", "any t1"]);
    }

    [Fact]
    public void ASideChatOnScreen_TakesItsOwnNotificationAsWell()
    {
        _dispatcher.Dispatch(new TopicsLoaded([Topic("t1", held: 4, read: 2)]));
        _dispatcher.Dispatch(new SelectTopic("t1"));
        _dispatcher.Dispatch(new AddTopic(StoredTopic.FromMetadata(TestChat.SideChat("side-1", "t1"))));

        _dispatcher.Dispatch(new OpenSideChat("t1", "side-1"));
        _shown.Closed.ShouldBe(["any t1", "any side-1"]);

        _dispatcher.Dispatch(new PageVisible());
        _shown.Closed.ShouldBe(["any t1", "any side-1", "any t1", "any side-1"]);
    }

    // What the page holds of the others is as old as its sleep: a reply it has not heard of is not read.
    [Fact]
    public void ThePageSeenAgain_ShowingNoConversation_TakesNothing()
    {
        _dispatcher.Dispatch(new TopicsLoaded([Topic("t1", held: 4, read: 2)]));

        _dispatcher.Dispatch(new PageVisible());

        _shown.Closed.ShouldBeEmpty();
    }

    // Read on another device while this one slept: the hub's list says so as the app comes back. An ask
    // waits for an answer however far the conversation was read, so only the replies' go.
    [Fact]
    public async Task TheHubsList_TakesTheRepliesOfTheConversationsItSaysAreRead_AndNoOthers()
    {
        _dispatcher.Dispatch(new TopicsLoaded(
            [Topic("read", held: 4, read: 4), Topic("unread", held: 5, read: 3), Topic("ahead", held: 2, read: 5)]));

        await Eventually.Until(() => _shown.Closed.Count > 0, "the read conversations' replies to be taken");
        _shown.Closed.ShouldBe(["replies read,ahead"]);
    }

    // The top of the list read again comes a row at a time, as does the hub's word that another device
    // read one: every row the hub hands over says how far its conversation was read. Which is asked
    // about first is nobody's promise: off the browser's one thread a row can arrive after the pass
    // before it took its list, and the two passes then run side by side.
    [Fact]
    public async Task RowsHandedOverOneByOne_TakeTheRepliesOfThoseRead()
    {
        _dispatcher.Dispatch(new UpdateTopic(Topic("read", held: 4, read: 4)));
        _dispatcher.Dispatch(new UpdateTopic(Topic("unread", held: 5, read: 3)));
        _dispatcher.Dispatch(new UpdateTopic(Topic("ahead", held: 2, read: 5)));

        await Eventually.Until(() => Replies().Count == 2, "the read conversations' replies to be taken");
        Replies().ShouldBe(["read", "ahead"], ignoreOrder: true);
    }

    // A list emptied for a switch of agent or space, or one holding nothing read, says nothing was read.
    [Fact]
    public async Task AListWithNothingRead_TakesNothing()
    {
        _dispatcher.Dispatch(new TopicsLoaded([]));
        _dispatcher.Dispatch(new TopicsLoaded([Topic("unread", held: 5, read: 3)]));
        _dispatcher.Dispatch(new UpdateTopic(Topic("unread", held: 6, read: 3)));

        await Eventually.Settle();
        _shown.Closed.ShouldBeEmpty();
    }

    private List<string> Replies() =>
        [.. _shown.Closed.SelectMany(asked => asked["replies ".Length..].Split(','))];

    private static StoredTopic Topic(string id, long held, long read) =>
        new() { TopicId = id, AgentId = "a1", Name = id, MessageCount = held, ReadPosition = read };
}