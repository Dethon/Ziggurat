using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class SideChatStateTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _store;

    public SideChatStateTests()
    {
        _store = new TopicsStore(_dispatcher);
        _dispatcher.Dispatch(new TopicsLoaded([MainChat("main-1"), MainChat("main-2")]));
        _dispatcher.Dispatch(new SelectTopic("main-1"));
    }

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToldOf_ItIsKeptUnderItsMainChat_AndNeverListed(bool begun)
    {
        _dispatcher.Dispatch<IAction>(begun ? new AddTopic(Side("side-1")) : new UpdateTopic(Side("side-1")));

        _store.State.Topics.Select(t => t.TopicId).ShouldBe(["main-1", "main-2"], ignoreOrder: true);
        _store.State.SideChatsOf("main-1").Select(t => t.TopicId).ShouldBe(["side-1"]);
        _store.State.SideChatsOf("main-2").ShouldBeEmpty();
        _store.State.Find("side-1").ShouldNotBeNull().SideOf.ShouldBe(new SideChatOf("main-1", "10:20"));
    }

    [Fact]
    public void ToldOfAgain_ItIsReplaced_AndTheLastWrittenComesFirst()
    {
        _dispatcher.Dispatch(new SideChatsLoaded("main-1", [Side("side-1", writtenAt: 2), Side("side-2", writtenAt: 1)]));

        _dispatcher.Dispatch(new UpdateTopic(Side("side-2", writtenAt: 3, name: "Renamed")));

        _store.State.SideChatsOf("main-1").Select(t => (t.TopicId, t.Name))
            .ShouldBe([("side-2", "Renamed"), ("side-1", "Aside")]);
    }

    // What the hub answers is all there are: one deleted while the page was away goes, and closes.
    [Fact]
    public void Loaded_TheyReplaceWhatWasHeld()
    {
        _dispatcher.Dispatch(new AddTopic(Side("side-1")));
        _dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        _dispatcher.Dispatch(new SideChatsLoaded("main-1", [Side("side-2")]));

        _store.State.SideChatsOf("main-1").Select(t => t.TopicId).ShouldBe(["side-2"]);
        _store.State.OpenSideChat.ShouldBeNull();
    }

    [Fact]
    public void Opened_ItIsOnScreenBesideItsMainChat()
    {
        _dispatcher.Dispatch(new AddTopic(Side("side-1")));
        _store.State.IsOnScreen("side-1").ShouldBeFalse();

        _dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        _store.State.OpenSideChat.ShouldNotBeNull().TopicId.ShouldBe("side-1");
        _store.State.SelectedTopicId.ShouldBe("main-1");
        (_store.State.IsOnScreen("main-1"), _store.State.IsOnScreen("side-1"), _store.State.IsOnScreen("main-2"), _store.State.IsOnScreen(null))
            .ShouldBe((true, true, false, false));
    }

    // It is its main chat's: another conversation opened has it off the screen, and coming back has it there again.
    [Fact]
    public void LeftWithItsMainChat_ItIsThereAgainAsThatIsOpened_UntilItIsClosed()
    {
        _dispatcher.Dispatch(new AddTopic(Side("side-1")));
        _dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        _dispatcher.Dispatch(new SelectTopic("main-2"));
        _store.State.OpenSideChat.ShouldBeNull();
        _store.State.IsOnScreen("side-1").ShouldBeFalse();

        _dispatcher.Dispatch(new SelectTopic("main-1"));
        _store.State.OpenSideChat.ShouldNotBeNull();

        _dispatcher.Dispatch(new CloseSideChat("main-1"));
        _store.State.OpenSideChat.ShouldBeNull();
        _store.State.SideChatsOf("main-1").ShouldHaveSingleItem();
    }

    [Fact]
    public void Removed_ItClosesAndLeavesItsMainChatOpen()
    {
        _dispatcher.Dispatch(new AddTopic(Side("side-1")));
        _dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        _dispatcher.Dispatch(new TopicRemoved("side-1"));

        _store.State.SideChatsOf("main-1").ShouldBeEmpty();
        _store.State.OpenSideChat.ShouldBeNull();
        _store.State.SelectedTopicId.ShouldBe("main-1");
    }

    [Fact]
    public void ItsMainChatRemoved_ItGoesWithIt()
    {
        _dispatcher.Dispatch(new AddTopic(Side("side-1")));
        _dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        _dispatcher.Dispatch(new TopicRemoved("main-1"));

        _store.State.Find("side-1").ShouldBeNull();
        _store.State.OpenSideChat.ShouldBeNull();
    }

    // Opened with nothing to ask yet, it stands under a name its first words replace: news of it under that name is no
    // reason to forget so.
    [Fact]
    public void AStandInName_IsKeptAsOne_WhileItIsTheName()
    {
        var opened = Side("side-1");
        opened.NameIsAStandIn = true;
        _dispatcher.Dispatch(new AddTopic(opened));

        _dispatcher.Dispatch(new UpdateTopic(Side("side-1")));
        _store.State.Find("side-1")!.NameIsAStandIn.ShouldBeTrue();
        _dispatcher.Dispatch(new SideChatsLoaded("main-1", [Side("side-1")]));
        _store.State.Find("side-1")!.NameIsAStandIn.ShouldBeTrue();

        _dispatcher.Dispatch(new UpdateTopic(Side("side-1", name: "What it was asked")));
        _store.State.Find("side-1")!.NameIsAStandIn.ShouldBeFalse();
    }

    private static StoredTopic MainChat(string topicId) => StoredTopic.FromMetadata(TestChat.Topic(topicId));

    private static StoredTopic Side(string topicId, int writtenAt = 0, string name = "Aside") =>
        StoredTopic.FromMetadata(TestChat.SideChat(topicId, "main-1") with
        {
            Name = name,
            LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(writtenAt)
        });
}