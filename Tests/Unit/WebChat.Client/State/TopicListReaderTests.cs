using System.Reactive.Linq;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// The rules every read of the list lands by, whichever effect asked for it. What asks for which read is
// each effect's own test.
public sealed class TopicListReaderTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly SpaceStore _spaceStore;
    private readonly FakeTopicService _topicService;
    private readonly FakeStreamResumeService _streamResumeService = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly TopicListReader _list;

    public TopicListReaderTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);
        _topicService = new FakeTopicService(_calls) { PageSize = 2 };

        _list = new TopicListReader(
            _dispatcher,
            _topicsStore,
            _spaceStore,
            _topicService,
            _streamResumeService,
            _clock,
            new RecordingLogger<TopicListReader>());
    }

    // An empty list said for a page still loading is taken for the hub's first answer (OpenTopicEffect), and
    // the conversation left open was looked for there and never opened.
    [Fact]
    public async Task WithNoAgentPicked_NothingIsReadAndNothingIsSaidOfTheList()
    {
        var loaded = 0;
        using var counting = _dispatcher.RegisterHandler<TopicsLoaded>(_ => loaded++);

        await _list.ReadFromTopAsync();
        await _list.ReadFurtherAsync();
        await _list.RefreshNewestAsync();

        loaded.ShouldBe(0);
        _calls.Calls.ShouldBeEmpty();
        _topicsStore.State.IsLoading.ShouldBeTrue();
    }

    [Fact]
    public async Task ReachingTheEndOfTheLastPage_AsksForNothingFurther()
    {
        // Three rows against a page of two, so the second page is short and ends the range.
        await GivenAListOf(3);
        await _list.ReadFurtherAsync();

        _topicsStore.State.Paging.HasMore.ShouldBeFalse();
        var asked = PagesAsked;

        await _list.ReadFurtherAsync();

        PagesAsked.ShouldBe(asked);
    }

    // The archive is the same query over the range below the cutoff, so it opens and pages like
    // the ordinary list and nothing about any topic is written to put it there.
    [Fact]
    public async Task TheArchive_IsReadFromItsOwnTop()
    {
        _topicService.ArchivedTopicIds.UnionWith(["topic-0", "topic-1"]);
        await GivenAListOf(4);

        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        await _list.ReadFromTopAsync();

        ListShown.ShouldBe(["topic-1", "topic-0"]);
    }

    [Fact]
    public async Task PagingTheArchive_KeepsAskingForTheArchivedRange()
    {
        _topicService.ArchivedTopicIds.UnionWith(Enumerable.Range(0, 4).Select(i => $"topic-{i}"));
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));

        await _list.ReadFromTopAsync();
        await _list.ReadFurtherAsync();

        ListShown.ShouldBe(["topic-3", "topic-2", "topic-1", "topic-0"]);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
    }

    // Choosing whose topics to list starts the list over from the top under the new filter, and every
    // page after it — a scroll, a search — keeps asking with it.
    [Fact]
    public async Task AFilteredList_IsReadUnderItsFilterOnEveryPage()
    {
        new[] { "me", "fran", "fran", "me", "fran" }
            .Select((owner, i) => Seeded(i) with { OwnerId = owner, TenantId = "home" })
            .ToList()
            .ForEach(topic => _topicService.SeedTopic(topic));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Of("fran")));

        await _list.ReadFromTopAsync();
        await _list.ReadFurtherAsync();

        ListShown.ShouldBe(["topic-4", "topic-2", "topic-1"]);

        _dispatcher.Dispatch(new SearchTopics("Topic"));
        await _list.ReadFromTopAsync();

        _calls.Calls[^1].ShouldStartWith("search:Topic");
        _topicService.Filters.ShouldAllBe(f => f == TopicFilter.Of("fran"));
    }

    // The client-side filter over loaded rows is gone: past the first page it could only ever
    // find what this client happened to hold.
    [Fact]
    public async Task ASearch_AsksTheServerAndReplacesTheList()
    {
        await GivenAListOf(4);

        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        await _list.ReadFromTopAsync();

        _calls.Calls.ShouldContain("search:Topic 0");
        ListShown.ShouldBe(["topic-0"]);
    }

    [Fact]
    public async Task PagingASearch_KeepsAskingTheSearchCall()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic"));

        await _list.ReadFromTopAsync();
        await _list.ReadFurtherAsync();

        ListShown.ShouldBe(["topic-3", "topic-2", "topic-1", "topic-0"]);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
    }

    // An emptied search box is the ordinary list again, not a search for nothing.
    [Fact]
    public async Task AClearedSearch_IsTheOrdinaryListAgain()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        await _list.ReadFromTopAsync();

        _dispatcher.Dispatch(new SearchTopics(""));
        await _list.ReadFromTopAsync();

        ListShown.ShouldBe(["topic-3", "topic-2"]);
    }

    // Typing is a hub call now, so it is not made on every keystroke: the pause is what turns a
    // typed word into one search rather than one per letter.
    [Fact]
    public void TypingAWord_SearchesOnceAfterThePause()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("To"));
        _list.ReadFromTopOnceTypingPauses();
        _clock.Advance(TimeSpan.FromMilliseconds(249));
        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        _list.ReadFromTopOnceTypingPauses();
        _clock.Advance(TimeSpan.FromMilliseconds(249));
        _calls.Calls.ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromMilliseconds(1));

        _calls.Calls.ShouldBe(["search:Topic 0"]);
    }

    // New activity is merged in rather than replacing, so the pages someone has scrolled through survive a
    // reply landing, and the row it is in stays where the person has it.
    [Fact]
    public async Task ReadingWhatWasLastWrittenTo_FreshensItsRow_WhereItStands()
    {
        await GivenAListOf(4);
        await _list.ReadFurtherAsync();
        _topicsStore.State.Topics.Count.ShouldBe(4);

        _topicService.SeedTopic(Seeded(0) with { LastMessageAt = _start.AddHours(1), MessageCount = 3 });

        await _list.RefreshNewestAsync();

        ListShown.ShouldBe(["topic-3", "topic-2", "topic-1", "topic-0"]);
        _topicsStore.State.Find("topic-0")!.MessageCount.ShouldBe(3);
    }

    // A conversation written to while the page was away may stand far down the list. It is held from the first
    // page on, or no badge would tell of it; its row is drawn only once the list has been read that far, or the
    // rows between would seem not to exist.
    [Fact]
    public async Task ATopicWrittenToFurtherDownThanTheListWasRead_IsHeld_AndListedOnlyOnceItIsReached()
    {
        SeedTopics(6);
        _topicService.SeedTopic(Seeded(0) with { LastMessageAt = _start.AddHours(1), MessageCount = 3 });
        _dispatcher.Dispatch(new SelectAgent("agent-1"));

        await _list.ReadFromTopAsync();

        ListShown.ShouldBe(["topic-5", "topic-4"]);
        UnreadSelectors.ComputeUnreadCounts(_topicsStore.State).ShouldBe(new Dictionary<string, int> { ["topic-0"] = 3 });

        await _list.ReadFurtherAsync();
        ListShown.ShouldBe(["topic-5", "topic-4", "topic-3", "topic-2"]);
        await _list.ReadFurtherAsync();
        ListShown.ShouldBe(["topic-5", "topic-4", "topic-3", "topic-2", "topic-1", "topic-0"]);
    }

    // The archive and a search answer a question, by last write; a place given by hand is the ordinary list's.
    [Fact]
    public async Task TheOrdinaryList_IsInThePersonsOrder_AndASearchIsNot()
    {
        SeedTopics(3);
        _topicService.SeedTopic(Seeded(0) with
        {
            RankBy = new Dictionary<string, string> { ["me"] = TopicPlace.RankOf(_start.AddDays(1)) }
        });
        _topicService.PageSize = 100;
        _dispatcher.Dispatch(new SelectAgent("agent-1"));

        await _list.ReadFromTopAsync();
        ListShown.ShouldBe(["topic-0", "topic-2", "topic-1"]);

        _dispatcher.Dispatch(new SearchTopics("Topic"));
        await _list.ReadFromTopAsync();
        ListShown.ShouldBe(["topic-2", "topic-1", "topic-0"]);
    }

    // A search and the archive are answers to a question the person asked; rows arriving into
    // them unasked would make them a different list than the one being read.
    [Theory]
    [InlineData("archive")]
    [InlineData("search")]
    public async Task ReadingWhatWasLastWrittenTo_OfAnythingButTheOrdinaryList_AsksForNothing(string shown)
    {
        await GivenAListOf(4);
        _dispatcher.Dispatch<IAction>(shown == "archive" ? new ShowArchivedTopics(true) : new SearchTopics("Topic 0"));
        _calls.Reset();

        await _list.RefreshNewestAsync();

        ListShown.ShouldBeEmpty();
        _calls.Calls.ShouldBeEmpty();
    }

    // Which replies are in flight comes with the page, so exactly those are resumed and nothing is asked
    // about any other. One further down the list is learnt of only as its page lands.
    [Fact]
    public async Task APage_ResumesTheRepliesItReported_AndNoOthers()
    {
        _topicService.LiveTopicIds.UnionWith(["topic-3", "topic-0"]);
        await GivenAListOf(4);
        _streamResumeService.ResumedTopicIds.ShouldBe(["topic-3"]);

        await _list.ReadFurtherAsync();

        _streamResumeService.ResumedTopicIds.ShouldBe(["topic-3", "topic-0"]);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("history:"));
    }

    // Not live is neither an empty list nor the end of one: storing it as either would empty the sidebar, or
    // leave the rest of the list unreachable until the next agent change.
    [Theory]
    [InlineData(Read.FromTop)]
    [InlineData(Read.Further)]
    [InlineData(Read.Newest)]
    public async Task APageThatCouldNotBeFetched_LeavesTheListAndItsCursorAsTheyWere(Read read)
    {
        await GivenAListOf(4);
        var held = _topicsStore.State.Paging;
        _topicService.NotLive = true;

        await AskAsync(read);

        _topicsStore.State.Paging.ShouldBe(held);
    }

    // The page was asked for on agent A's list; by the time it lands the person is reading
    // agent B's. Landing it would merge A's rows into B's list and install A's cursor.
    [Theory]
    [InlineData(Read.FromTop)]
    [InlineData(Read.Further)]
    [InlineData(Read.Newest)]
    public async Task APageOnItsWayWhenTheAgentChanges_IsDropped(Read read)
    {
        await GivenAListOf(4);
        var inFlight = HoldPages(read);

        _dispatcher.Dispatch(new SelectAgent("agent-2"));
        var other = StoredTopic.FromMetadata(Seeded(0) with { TopicId = "topic-b", AgentId = "agent-2" });
        _dispatcher.Dispatch(new TopicsLoaded([other], "cursor-b"));
        await ReleaseAsync(inFlight);

        ListShown.ShouldBe(["topic-b"]);
        _topicsStore.State.Paging.Cursor.ShouldBe("cursor-b");
    }

    // An ordinary page still on the wire when the archive opens belongs to the range no longer
    // shown, so it lands nowhere.
    [Theory]
    [InlineData(Read.FromTop)]
    [InlineData(Read.Further)]
    [InlineData(Read.Newest)]
    public async Task AnOrdinaryPageOnItsWayWhenTheArchiveOpens_IsDropped(Read read)
    {
        _topicService.ArchivedTopicIds.Add("topic-0");
        await GivenAListOf(4);
        var inFlight = HoldPages(read);

        // The archive's own first page is not held back behind it.
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        await Ungated(_list.ReadFromTopAsync);
        ListShown.ShouldBe(["topic-0"]);
        await ReleaseAsync(inFlight);

        ListShown.ShouldBe(["topic-0"]);
    }

    // The answer for "Topic 0" arrives while the box already says "Topic 1": showing it would
    // caption one query's rows with another query's text.
    [Fact]
    public async Task ASearchAnswerForAStaleQuery_IsDropped()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        var inFlight = HoldPages(Read.FromTop);

        _dispatcher.Dispatch(new SearchTopics("Topic 1"));
        await ReleaseAsync(inFlight);

        ListShown.ShouldBeEmpty();
    }

    // Asks for one page overlap: the list scrolled or drawn twice, a toggle pressed twice, a connection renewed
    // for an access change, which both the catch-up and the access change read the list after. Fetched twice,
    // the same rows were asked of the hub twice and a page someone had scrolled to was let go as the second landed.
    [Theory]
    [InlineData(Read.FromTop)]
    [InlineData(Read.Further)]
    public async Task TwoAsksForOnePage_ShareItsFetch_AndAreBothAnsweredAsItLands(Read read)
    {
        await GivenAListOf(4);
        _topicService.SeedTopic(Seeded(4));
        _calls.Reset();
        var inFlight = HoldPages(read);

        var second = AskAsync(read);
        await Tests.Eventually.Settle();
        second.IsCompleted.ShouldBeFalse();
        await ReleaseAsync(inFlight);
        await second;

        PagesAsked.ShouldBe(1);
        ListShown.ShouldBe(read == Read.FromTop
            ? ["topic-4", "topic-3"]
            : ["topic-3", "topic-2", "topic-1", "topic-0"]);
    }

    // A page asked for on one connection and again on the next: the first is lost with its connection, and the
    // ask that had counted on it was the only one the connection that came back would make.
    [Theory]
    [InlineData(Read.FromTop)]
    [InlineData(Read.Further)]
    public async Task AnAskSharingAFetchTheConnectionIsLostUnder_IsMadeAgain(Read read)
    {
        await GivenAListOf(4);
        _topicService.SeedTopic(Seeded(4));
        _topicService.LostPages = 1;
        var lost = HoldPages(read);

        var second = AskAsync(read);
        await ReleaseAsync(lost);
        await second;

        ListShown.ShouldBe(read == Read.FromTop
            ? ["topic-4", "topic-3"]
            : ["topic-3", "topic-2", "topic-1", "topic-0"]);
    }

    [Fact]
    public async Task EveryAskSharingAFetchTheHubRefuses_IsToldOfTheRefusal()
    {
        await GivenAListOf(4);
        _topicService.ThrowOnGetAllTopics = new InvalidOperationException("the list could not be read");
        var first = HoldPages(Read.FromTop);
        var second = _list.ReadFromTopAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => ReleaseAsync(first)))
            .Message.ShouldBe("the list could not be read");
        await Should.ThrowAsync<InvalidOperationException>(() => second);

        // A refusal is over once told: the next ask is the hub's to answer.
        _topicService.ThrowOnGetAllTopics = null;
        _topicService.SeedTopic(Seeded(4));
        await _list.ReadFromTopAsync();
        ListShown.ShouldBe(["topic-4", "topic-3"]);
    }

    // Turned away from a list and back while its page is on its way: the page is that list's still.
    [Fact]
    public async Task AListTurnedBackToWhileItsPageIsOnItsWay_IsFetchedOnce()
    {
        SeedTopics(2);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        var first = HoldPages(Read.FromTop);
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        var archive = _list.ReadFromTopAsync();

        _dispatcher.Dispatch(new ShowArchivedTopics(false));
        var back = _list.ReadFromTopAsync();
        await ReleaseAsync(first);
        await Task.WhenAll(archive, back);

        ListShown.ShouldBe(["topic-1", "topic-0"]);
        _calls.Calls.ShouldBe(["topics:agent-1", "archived:agent-1"]);
    }

    // The list asks for its next page as it is drawn, and never again until something draws it. A first page
    // replacing the list under a fetch makes that fetch's answer a continuation of nothing, so it is dropped;
    // the new list's ask, held back for it, was then lost, and the sidebar stayed at its first page.
    [Fact]
    public async Task AListReadAgainWhileItsNextPageIsOnItsWay_StillGetsItsOwnNextPage()
    {
        await GivenAListOf(6);
        await _list.ReadFurtherAsync();
        var old = HoldPages(Read.Further);
        var oldGate = _topicService.PageGate!;

        await Ungated(_list.ReadFromTopAsync);
        var next = HoldPages(Read.Further);
        oldGate.SetResult();
        await old;
        ListShown.ShouldBe(["topic-5", "topic-4"]);
        await ReleaseAsync(next);

        ListShown.ShouldBe(["topic-5", "topic-4", "topic-3", "topic-2"]);
    }

    // Drawn with the page that just landed, a list still too short to scroll asks for the next at once.
    // Swallowed as an ask of the fetch it came from, nothing asked again until something else drew the list.
    [Fact]
    public async Task AListStillShortOnceAPageLands_AsksForTheNext()
    {
        await GivenAListOf(6);
        using var drawn = _topicsStore.StateObservable
            .Select(state => state.Topics.Count)
            .DistinctUntilChanged()
            .Skip(1)
            .Subscribe(count => _ = _list.ReadFurtherAsync());

        await _list.ReadFurtherAsync();

        await Tests.Eventually.Until(() => _topicsStore.State.Topics.Count == 6, "the list to be filled to its end");
    }

    // The answer was read before the delete committed and lands after the row was confirmed gone, or after the
    // topic was archived out of the list. A range stamp sees neither, so without its own check the page brings
    // the row back; and it lands without that row, not dropped whole.
    [Theory]
    [InlineData(Read.FromTop, "deleted")]
    [InlineData(Read.Further, "deleted")]
    [InlineData(Read.Newest, "deleted")]
    [InlineData(Read.FromTop, "archived")]
    [InlineData(Read.Further, "archived")]
    [InlineData(Read.Newest, "archived")]
    public async Task APageOnItsWayWhenATopicLeavesTheList_LandsWithoutIt(Read read, string left)
    {
        await GivenAListOf(4);
        var (gone, staying) = read == Read.Further ? (1, 0) : (3, 2);
        _topicService.SeedTopic(Seeded(staying) with { Name = "Told by the page" });
        var inFlight = HoldPages(read);

        _dispatcher.Dispatch<IAction>(left == "deleted"
            ? new TopicRemoved($"topic-{gone}")
            : new UpdateTopic(StoredTopic.FromMetadata(Seeded(gone) with { ArchivedByHand = true })));
        await ReleaseAsync(inFlight);

        ListShown.ShouldNotContain($"topic-{gone}");
        _topicsStore.State.Find($"topic-{staying}")!.Name.ShouldBe("Told by the page");
    }

    [Fact]
    public async Task AnArchivedPageOnItsWayWhenARowIsDeleted_LandsWithoutIt()
    {
        SeedTopics(2);
        _topicService.ArchivedTopicIds.UnionWith(["topic-0", "topic-1"]);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        var inFlight = HoldPages(Read.FromTop);

        _dispatcher.Dispatch(new TopicRemoved("topic-1"));
        await ReleaseAsync(inFlight);

        ListShown.ShouldBe(["topic-0"]);
    }

    // A page asked since is the server's own word: one brought back by a reply has its row again.
    [Fact]
    public async Task APageAskedAfterATopicWasArchived_ListsItAgainOnceItIsBack()
    {
        await GivenAListOf(2);
        _dispatcher.Dispatch(new UpdateTopic(StoredTopic.FromMetadata(Seeded(1) with { ArchivedByHand = true })));
        ListShown.ShouldBe(["topic-0"]);

        await _list.RefreshNewestAsync();

        ListShown.ShouldBe(["topic-1", "topic-0"]);
    }

    // News a search has no row for says nothing about what the search is about to find.
    [Fact]
    public async Task ASearchOnItsWayWhenATopicIsToldOf_StillFindsIt()
    {
        SeedTopics(1);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic"));
        var inFlight = HoldPages(Read.FromTop);

        _dispatcher.Dispatch(new UpdateTopic(StoredTopic.FromMetadata(Seeded(0))));
        await ReleaseAsync(inFlight);

        ListShown.ShouldBe(["topic-0"]);
    }

    public enum Read
    {
        FromTop,
        Further,
        Newest
    }

    private IEnumerable<string> ListShown => _topicsStore.State.Paging.Listed.Select(t => t.TopicId);

    private int PagesAsked => _calls.Calls.Count(call => call.StartsWith("topics:"));

    private Task AskAsync(Read read) => read switch
    {
        Read.FromTop => _list.ReadFromTopAsync(),
        Read.Further => _list.ReadFurtherAsync(),
        _ => _list.RefreshNewestAsync()
    };

    private async Task GivenAListOf(int count)
    {
        SeedTopics(count);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await _list.ReadFromTopAsync();
    }

    // The read asked for and its page held on the wire, so the list can change under it.
    private Task HoldPages(Read read)
    {
        _topicService.PageGate = new TaskCompletionSource();
        return AskAsync(read);
    }

    private Task ReleaseAsync(Task inFlight)
    {
        _topicService.PageGate!.SetResult();
        return inFlight;
    }

    // Answered at once, while the pages already asked for stay held.
    private async Task Ungated(Func<Task> read)
    {
        var gate = _topicService.PageGate;
        _topicService.PageGate = null;
        await read();
        _topicService.PageGate = gate;
    }

    private void SeedTopics(int count) =>
        Enumerable.Range(0, count).ToList().ForEach(i => _topicService.SeedTopic(Seeded(i)));

    private static TopicMetadata Seeded(int i) =>
        new($"topic-{i}", 100 + i, 0, "agent-1", $"Topic {i}", _start.AddMinutes(i), _start.AddMinutes(i));

    public void Dispose()
    {
        _list.Dispose();
        _topicsStore.Dispose();
        _spaceStore.Dispose();
    }
}