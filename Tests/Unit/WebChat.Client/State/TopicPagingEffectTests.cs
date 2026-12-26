using System.Reactive.Linq;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class TopicPagingEffectTests : IDisposable
{
    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly SpaceStore _spaceStore;
    private readonly FakeTopicService _topicService;
    private readonly FakeStreamResumeService _streamResumeService = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly TopicPagingEffect _effect;

    public TopicPagingEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);
        _topicService = new FakeTopicService(_calls) { PageSize = 2 };

        _effect = new TopicPagingEffect(
            _dispatcher,
            _topicsStore,
            _topicService,
            _spaceStore,
            _streamResumeService,
            _clock,
            new RecordingLogger<TopicPagingEffect>());
    }

    [Fact]
    public async Task ReachingTheEndOfTheLastPage_AsksForNothingFurther()
    {
        // Three rows against a page of two, so the second page is short and ends the range.
        SeedTopics(3);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        await _effect.LoadNextPageAsync();

        _topicsStore.State.Paging.HasMore.ShouldBeFalse();
        var asked = _calls.Calls.Count(c => c.StartsWith("topics:"));

        await _effect.LoadNextPageAsync();

        _calls.Calls.Count(c => c.StartsWith("topics:")).ShouldBe(asked);
    }

    // Scrolling asks repeatedly while the person keeps moving. Two fetches for the same rows
    // would append the same page twice.
    [Fact]
    public async Task TwoAsksWhileOneIsInFlight_FetchOnePage()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();

        await Task.WhenAll(_effect.LoadNextPageAsync(), _effect.LoadNextPageAsync());

        _topicsStore.State.Topics.Select(t => t.TopicId)
            .ShouldBe(["topic-3", "topic-2", "topic-1", "topic-0"]);
    }

    // Not live is not the end of the range: storing it as one would leave the rest of the list
    // unreachable until the next agent change.
    [Fact]
    public async Task APageThatCouldNotBeFetched_LeavesTheCursorWhereItWas()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        var cursor = _topicsStore.State.Paging.Cursor;
        _topicService.NotLive = true;

        await _effect.LoadNextPageAsync();

        _topicsStore.State.Paging.Cursor.ShouldBe(cursor);
        _topicsStore.State.Paging.HasMore.ShouldBeTrue();
    }

    // The archive is the same query over the range below the cutoff, so it opens and pages like
    // the ordinary list and nothing about any topic is written to put it there.
    [Fact]
    public async Task ShowingTheArchive_ReadsTheOtherRangeFromTheTop()
    {
        SeedTopics(4);
        _topicService.ArchivedTopicIds.Add("topic-0");
        _topicService.ArchivedTopicIds.Add("topic-1");
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();

        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        await _effect.LoadFirstPageAsync();

        _topicsStore.State.ShowingArchived.ShouldBeTrue();
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-1", "topic-0"]);
    }

    // Choosing whose topics to list starts the list over from the top under the new filter, and every
    // page after it — a scroll, a search — keeps asking with it.
    [Fact]
    public async Task FilteringTheList_ReadsItFromTheTopUnderTheFilter_AndKeepsIt()
    {
        var start = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);
        foreach (var (i, owner) in new[] { (0, "me"), (1, "fran"), (2, "fran"), (3, "me"), (4, "fran") })
        {
            _topicService.SeedTopic(new global::Domain.DTOs.WebChat.TopicMetadata(
                $"topic-{i}", 100 + i, 0, "agent-1", $"Topic {i}", start, start.AddMinutes(i), OwnerId: owner, TenantId: "home"));
        }

        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new FilterTopics(global::Domain.DTOs.WebChat.TopicFilter.Of("fran")));
        await _effect.LoadFirstPageAsync();
        await _effect.LoadNextPageAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-4", "topic-2", "topic-1"]);
        _topicService.Filters.ShouldAllBe(f => f == global::Domain.DTOs.WebChat.TopicFilter.Of("fran"));

        _dispatcher.Dispatch(new SearchTopics("Topic"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually.Until(() => _calls.Calls.Any(c => c.StartsWith("search:")), "the search to be asked");
        _topicService.Filters[^1].ShouldBe(global::Domain.DTOs.WebChat.TopicFilter.Of("fran"));
    }

    [Fact]
    public async Task PagingTheArchive_KeepsAskingForTheArchivedRange()
    {
        SeedTopics(4);
        Enumerable.Range(0, 4).ToList().ForEach(i => _topicService.ArchivedTopicIds.Add($"topic-{i}"));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        await _effect.LoadFirstPageAsync();

        await _effect.LoadNextPageAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId)
            .ShouldBe(["topic-3", "topic-2", "topic-1", "topic-0"]);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
    }

    // The client-side filter over loaded rows is gone: past the first page it could only ever
    // find what this client happened to hold.
    [Fact]
    public async Task Searching_AsksTheServerAndReplacesTheList()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();

        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        await _effect.LoadFirstPageAsync();

        _calls.Calls.ShouldContain("search:Topic 0");
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-0"]);
    }

    [Fact]
    public async Task PagingASearch_KeepsAskingTheSearchCall()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic"));
        await _effect.LoadFirstPageAsync();

        await _effect.LoadNextPageAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId)
            .ShouldBe(["topic-3", "topic-2", "topic-1", "topic-0"]);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
    }

    // Typing is a hub call now, so it is not made on every keystroke: the pause is what turns a
    // typed word into one search rather than one per letter.
    [Fact]
    public void TypingAWord_SearchesOnceAfterThePause()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("To"));
        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        _calls.Calls.ShouldNotContain(call => call.StartsWith("search:"));

        _clock.Advance(TimeSpan.FromMilliseconds(250));

        _calls.Calls.Count(call => call.StartsWith("search:")).ShouldBe(1);
        _calls.Calls.ShouldContain("search:Topic 0");
    }

    // An emptied search box is the ordinary list again, not a search for nothing.
    [Fact]
    public async Task ClearingTheSearch_ReadsTheOrdinaryListAgain()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        await _effect.LoadFirstPageAsync();

        _dispatcher.Dispatch(new SearchTopics(""));
        await _effect.LoadFirstPageAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-3", "topic-2"]);
    }

    // New activity arrives as a push and inserts at the top. Merged rather than replacing, so the
    // pages someone has scrolled through survive a reply landing.
    [Fact]
    public async Task RefreshingTheTop_MovesABumpedRowUpWithoutCollapsingTheLoadedPages()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        await _effect.LoadNextPageAsync();
        _topicsStore.State.Topics.Count.ShouldBe(4);

        // The oldest conversation gains a message, which on the server moves it to the top.
        var start = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);
        _topicService.SeedTopic(new global::Domain.DTOs.WebChat.TopicMetadata(
            "topic-0", 100, 0, "agent-1", "Topic 0", start, start.AddHours(1), MessageCount: 3));

        await _effect.RefreshTopAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId)
            .ShouldBe(["topic-0", "topic-3", "topic-2", "topic-1"]);
        _topicsStore.State.Topics[0].MessageCount.ShouldBe(3);
    }

    // A search and the archive are answers to a question the person asked; rows arriving into
    // them unasked would make them a different list than the one being read.
    [Fact]
    public async Task RefreshingTheTop_WhileShowingTheArchive_ChangesNothing()
    {
        SeedTopics(4);
        _topicService.ArchivedTopicIds.Add("topic-0");
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        await _effect.LoadFirstPageAsync();
        _calls.Reset();

        await _effect.RefreshTopAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-0"]);
        _calls.Calls.ShouldBeEmpty();
    }

    // The page was asked for on agent A's list; by the time it lands the person is reading
    // agent B's. Landing it would merge A's rows into B's list and install A's cursor.
    [Fact]
    public async Task APageInFlightWhenTheAgentChanges_IsDropped()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadNextPageAsync();

        _dispatcher.Dispatch(new SelectAgent("agent-2"));
        var start = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);
        _dispatcher.Dispatch(new TopicsLoaded(
            [global::WebChat.Client.Models.StoredTopic.FromMetadata(new global::Domain.DTOs.WebChat.TopicMetadata(
                "topic-b", 200, 0, "agent-2", "Topic B", start, null))],
            "cursor-b"));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-b"]);
        _topicsStore.State.Paging.Cursor.ShouldBe("cursor-b");
    }

    // The list asks for its next page as it is drawn, and an ask made while a fetch is in flight is
    // swallowed for that fetch's sake. A first page replacing the list under the fetch makes its answer
    // a continuation of nothing, so it is dropped: the swallowed ask was then the only one the new list
    // would ever make (nothing draws again), and the sidebar stayed at its first page.
    [Fact]
    public async Task AnAskSwallowedByAFetchWhoseAnswerIsDropped_IsAskedAgain()
    {
        SeedTopics(6);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        await _effect.LoadNextPageAsync();
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadNextPageAsync();

        await LoadFirstPageUngatedAsync();
        await _effect.LoadNextPageAsync();
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.Select(t => t.TopicId)
            .ShouldBe(["topic-5", "topic-4", "topic-3", "topic-2"]);
    }

    // Drawn with the page that just landed, a list still too short to scroll asks for the next at once.
    // Swallowed as an ask of the fetch it came from, nothing asked again until something else drew the list.
    [Fact]
    public async Task AListStillShortOnceAPageLands_AsksForTheNext()
    {
        SeedTopics(6);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        using var drawn = _topicsStore.StateObservable
            .Select(state => state.Topics.Count)
            .DistinctUntilChanged()
            .Skip(1)
            .Subscribe(_ => _dispatcher.Dispatch(new LoadMoreTopics()));

        await _effect.LoadNextPageAsync();

        await Eventually.Until(() => _topicsStore.State.Topics.Count == 6, "the list to be filled to its end");
    }

    // An ordinary page still on the wire when the archive opens belongs to the range no longer
    // shown, so it lands nowhere.
    [Fact]
    public async Task AnOrdinaryPageInFlightWhenTheArchiveOpens_IsDropped()
    {
        SeedTopics(4);
        _topicService.ArchivedTopicIds.Add("topic-0");
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        var gate = _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadNextPageAsync();

        // The archive's own first page answers straight away; the ordinary page is still held.
        _topicService.PageGate = null;
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        gate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-0"]);
    }

    // The answer for "Topic 0" arrives while the box already says "Topic 1": showing it would
    // caption one query's rows with another query's text.
    [Fact]
    public async Task ASearchAnswerForAStaleQuery_IsDropped()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic 0"));
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadFirstPageAsync();

        _dispatcher.Dispatch(new SearchTopics("Topic 1"));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    // Scroll-driven fetches already swallow overlapping asks; first pages have to as well, or
    // a toggle asked twice fetches the same rows twice.
    [Fact]
    public async Task TwoFirstPageAsksForTheSameRange_FetchOnce()
    {
        SeedTopics(2);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _topicService.PageGate = new TaskCompletionSource();

        var first = _effect.LoadFirstPageAsync();
        var second = _effect.LoadFirstPageAsync();
        _topicService.PageGate.SetResult();
        await Task.WhenAll(first, second);

        _calls.Calls.Count(call => call.StartsWith("topics:")).ShouldBe(1);
    }

    // A refresh is a page fetch like any other: one asked on agent A's list upserts nothing
    // into agent B's.
    [Fact]
    public async Task ARefreshInFlightWhenTheAgentChanges_LandsNothing()
    {
        SeedTopics(1);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.RefreshTopAsync();

        _dispatcher.Dispatch(new SelectAgent("agent-2"));
        _dispatcher.Dispatch(new TopicsLoaded([]));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    // The refresh's answer was read before the delete committed and lands after the row was
    // confirmed gone. A range stamp cannot see a delete, so without its own check the refresh
    // resurrects the deleted row.
    [Fact]
    public async Task ARefreshInFlightWhenARowIsDeleted_DoesNotResurrectIt()
    {
        SeedTopics(1);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.RefreshTopAsync();

        _dispatcher.Dispatch(new TopicRemoved("topic-0"));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    // Archiving is as invisible to a page already on its way as a delete is, whichever way it was asked.
    [Theory]
    [InlineData("refresh")]
    [InlineData("first")]
    [InlineData("next")]
    public async Task APageInFlightWhenATopicIsArchived_DoesNotBringItsRowBack(string asked)
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        var archived = asked == "next" ? 1 : 3;
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = asked switch
        {
            "refresh" => _effect.RefreshTopAsync(),
            "first" => _effect.LoadFirstPageAsync(),
            _ => _effect.LoadNextPageAsync()
        };

        _dispatcher.Dispatch(new UpdateTopic(SeededTopic(archived, archivedByHand: true)));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.ShouldNotBeEmpty();
        _topicsStore.State.Topics.ShouldNotContain(t => t.TopicId == $"topic-{archived}");
    }

    // A page asked since is the server's own word: one brought back by a reply has its row again.
    [Fact]
    public async Task APageAskedAfterATopicWasArchived_ListsItAgainOnceItIsBack()
    {
        SeedTopics(2);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        _dispatcher.Dispatch(new UpdateTopic(SeededTopic(1, archivedByHand: true)));
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-0"]);

        await _effect.RefreshTopAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-1", "topic-0"]);
    }

    // News a search has no row for says nothing about what the search is about to find.
    [Fact]
    public async Task ASearchInFlightWhenATopicIsToldOf_StillFindsIt()
    {
        SeedTopics(1);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SearchTopics("Topic"));
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadFirstPageAsync();

        _dispatcher.Dispatch(new UpdateTopic(SeededTopic(0)));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-0"]);
    }

    // The same delete-blind answer on the scroll path: the page below the cursor was read
    // before the delete and must land without the deleted row, not be dropped whole.
    [Fact]
    public async Task APageInFlightWhenARowIsDeleted_LandsWithoutIt()
    {
        SeedTopics(4);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadNextPageAsync();

        _dispatcher.Dispatch(new TopicRemoved("topic-1"));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-3", "topic-2", "topic-0"]);
    }

    // And on a first page: the archive or a search opened moments before a delete confirmed
    // must not reintroduce the row its answer was too early to see removed.
    [Fact]
    public async Task AFirstPageInFlightWhenARowIsDeleted_LandsWithoutIt()
    {
        SeedTopics(2);
        _topicService.ArchivedTopicIds.Add("topic-0");
        _topicService.ArchivedTopicIds.Add("topic-1");
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        _topicService.PageGate = new TaskCompletionSource();
        var inFlight = _effect.LoadFirstPageAsync();

        _dispatcher.Dispatch(new TopicRemoved("topic-1"));
        _topicService.PageGate.SetResult();
        await inFlight;

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-0"]);
    }

    // A page left in the background and looked at again asks nothing by itself while its connection held,
    // and what it shows of the list is then as old as the last thing told to it: the top is read again,
    // which is also what says which conversations were read elsewhere meanwhile (ShownNotificationsEffect).
    [Fact]
    public async Task ThePageSeenAgain_ReadsTheTopOfTheListAgain()
    {
        SeedTopics(2);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        await LoadFirstPageAsync();
        _topicService.SeedTopic(Seeded(1) with { Name = "Renamed elsewhere" });

        _dispatcher.Dispatch(new global::WebChat.Client.State.Visits.PageVisible());

        await Eventually.Until(
            () => _topicsStore.State.Find("topic-1")?.Name == "Renamed elsewhere", "the row's new copy to be held");
    }

    private void SeedTopics(int count)
    {
        foreach (var i in Enumerable.Range(0, count))
        {
            _topicService.SeedTopic(Seeded(i));
        }
    }

    private static readonly DateTimeOffset _start = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    private static global::Domain.DTOs.WebChat.TopicMetadata Seeded(int i) =>
        new($"topic-{i}", 100 + i, 0, "agent-1", $"Topic {i}", _start, _start.AddMinutes(i));

    private static global::WebChat.Client.Models.StoredTopic SeededTopic(int i, bool archivedByHand = false) =>
        global::WebChat.Client.Models.StoredTopic.FromMetadata(Seeded(i) with { ArchivedByHand = archivedByHand });

    private async Task LoadFirstPageAsync()
    {
        var page = await _topicService.GetTopicPageAsync("agent-1");
        _dispatcher.Dispatch(new TopicsLoaded(
            page.Value!.Topics.Select(global::WebChat.Client.Models.StoredTopic.FromMetadata).ToList(),
            page.Value.NextCursor));
    }

    private async Task LoadFirstPageUngatedAsync()
    {
        var gate = _topicService.PageGate;
        _topicService.PageGate = null;
        await LoadFirstPageAsync();
        _topicService.PageGate = gate;
    }

    public void Dispose()
    {
        _effect.Dispose();
        _topicsStore.Dispose();
        _spaceStore.Dispose();
    }
}