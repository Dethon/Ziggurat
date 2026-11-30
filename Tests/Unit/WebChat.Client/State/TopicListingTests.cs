using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// A row is held only while the list's filter lists it, however it arrives: news from the hub, a topic
// this page started, a rename or a share the page made itself. A row the filter leaves out would sit
// in another person's list and count on its badge until the next reload took it away.
public sealed class TopicListingTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;

    public TopicListingTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _dispatcher.Dispatch(new SignedIn(new SignedInPerson("olga", "Olga", null, "home", ["member", "sees-all"])));
    }

    private static StoredTopic Topic(string id, string owner) => new()
    {
        TopicId = id, AgentId = "jonas", Name = id, ChatId = 1, ThreadId = 1, OwnerId = owner, TenantId = "home"
    };

    [Fact]
    public void ATopicTheFilterLeavesOut_GetsNoRow_WhetherAddedOrUpdated()
    {
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Of("fran")));

        _dispatcher.Dispatch(new AddTopic(Topic("olgas-new", "olga")));
        _dispatcher.Dispatch(new UpdateTopic(Topic("olgas-renamed", "olga")));

        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    [Fact]
    public void ARowTheFilterNoLongerLists_IsLetGo_AndAnOpenTopicStaysOpen()
    {
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Everyone));
        _dispatcher.Dispatch(new TopicsLoaded([Topic("frans", "fran")]));
        _dispatcher.Dispatch(new SelectTopic("frans"));
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Mine));
        _dispatcher.Dispatch(new TopicsLoaded([]));

        _dispatcher.Dispatch(new UpdateTopic(Topic("frans", "fran")));

        _topicsStore.State.Topics.ShouldBeEmpty();
        _topicsStore.State.SelectedTopicId.ShouldBe("frans");
    }

    [Fact]
    public void ATopicTheFilterLists_GetsItsRow()
    {
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Of("fran")));

        _dispatcher.Dispatch(new AddTopic(Topic("frans", "fran")));

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["frans"]);
    }

    private static readonly DateTime _written = new(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc);

    private static StoredTopic Olgas(string id = "olgas", bool archivedByHand = false, DateTime? writtenAt = null)
    {
        var topic = Topic(id, "olga");
        topic.ArchivedByHand = archivedByHand;
        topic.LastMessageAt = writtenAt ?? _written;
        return topic;
    }

    [Fact]
    public void ATopicArchivedByHand_LeavesTheOrdinaryList_AndAnOpenOneStaysOpen()
    {
        _dispatcher.Dispatch(new TopicsLoaded([Olgas()]));
        _dispatcher.Dispatch(new SelectTopic("olgas"));

        _dispatcher.Dispatch(new UpdateTopic(Olgas(archivedByHand: true)));

        _topicsStore.State.Topics.ShouldBeEmpty();
        _topicsStore.State.SelectedTopicId.ShouldBe("olgas");
        _topicsStore.State.Find("olgas").ShouldNotBeNull().ArchivedByHand.ShouldBeTrue();
    }

    [Fact]
    public void ATopicBroughtBack_ReturnsToTheOrdinaryList()
    {
        _dispatcher.Dispatch(new UpdateTopic(Olgas()));

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["olgas"]);
    }

    [Fact]
    public void TheArchive_TakesATopicArchivedMeanwhile_AndLetsOneTakenBackGo()
    {
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        _dispatcher.Dispatch(new TopicsLoaded([]));

        _dispatcher.Dispatch(new UpdateTopic(Olgas(archivedByHand: true)));
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["olgas"]);

        _dispatcher.Dispatch(new UpdateTopic(Olgas()));
        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    // Only the server knows the horizon, so a row it listed as archived by its age stays through a rename
    // or a read and goes once it is written to; news of any other current topic is no row of the archive.
    [Fact]
    public void TheArchive_KeepsATopicArchivedByItsAge_UntilItIsWrittenTo()
    {
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        _dispatcher.Dispatch(new TopicsLoaded([Olgas("aged")]));

        var renamed = Olgas("aged");
        renamed.Name = "renamed";
        _dispatcher.Dispatch(new UpdateTopic(renamed));
        _dispatcher.Dispatch(new UpdateTopic(Olgas("current")));
        _topicsStore.State.Topics.Select(t => t.Name).ShouldBe(["renamed"]);

        _dispatcher.Dispatch(new UpdateTopic(Olgas("aged", writtenAt: _written.AddDays(90))));
        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    // A search is of both lists, and its rows are what it found: news changes one and adds none.
    [Fact]
    public void ASearch_KeepsATopicArchivedMeanwhile_AndTakesNoOther()
    {
        _dispatcher.Dispatch(new SearchTopics("plum"));
        _dispatcher.Dispatch(new TopicsLoaded([Olgas()]));

        _dispatcher.Dispatch(new UpdateTopic(Olgas(archivedByHand: true)));
        _dispatcher.Dispatch(new UpdateTopic(Olgas("unfound")));

        var row = _topicsStore.State.Topics.ShouldHaveSingleItem();
        (row.TopicId, row.ArchivedByHand).ShouldBe(("olgas", true));
    }

    // What the header shows and a send is made from, whichever list is beside the conversation.
    [Fact]
    public void TheOpenTopic_IsFoundWithoutARow_AsItWasLastTold()
    {
        _dispatcher.Dispatch(new TopicsLoaded([Olgas()]));
        _dispatcher.Dispatch(new SelectTopic("olgas"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        _dispatcher.Dispatch(new TopicsLoaded([]));

        var renamed = Olgas();
        renamed.Name = "renamed";
        _dispatcher.Dispatch(new UpdateTopic(renamed));

        _topicsStore.State.Topics.ShouldBeEmpty();
        _topicsStore.State.Find("olgas").ShouldNotBeNull().Name.ShouldBe("renamed");
        _topicsStore.State.Find("another").ShouldBeNull();
        _topicsStore.State.Find(null).ShouldBeNull();
    }

    public void Dispose() => _topicsStore.Dispose();
}