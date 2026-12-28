using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Integration.StateManagers;

public partial class RedisThreadStateStoreTests
{
    private static readonly TopicViewer _asLaura = new(_laura.UserId, _laura.TenantId);

    private static async Task<IEnumerable<string>> RankedAsync(
        RedisThreadStateStore store, string agentId, TopicViewer viewer, IReadOnlyList<string>? alsoSpaces = null,
        TopicFilter? filter = null) =>
        (await store.GetRankedTopicPageAsync(agentId, "default", viewer, null, 50, alsoSpaces, filter)).Topics.Select(t => t.Name);

    private static Task<TopicMetadata?> MoveAsync(
        RedisThreadStateStore store, string agentId, TopicViewer viewer, int topic, int? after) =>
        store.MoveTopicAsync(
            agentId, "default", viewer, 600 + topic, $"t-{agentId}-{topic}", after is null ? null : $"t-{agentId}-{after}");

    private static FakeTimeProvider ClockAt(int day) => new(new DateTimeOffset(2026, 5, day, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task GetRankedTopicPageAsync_IsTheNewestBegunFirst_WhateverIsWritten()
    {
        var clock = ClockAt(1);
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-ranked", count: 3);

        await store.AppendMessagesAsync(HistoryKey("agent-ranked", 600), [new ChatMessage(ChatRole.User, "back again")]);

        (await RankedAsync(store, "agent-ranked", _anyone)).ShouldBe(["topic-2", "topic-1", "topic-0"]);
    }

    [Fact]
    public async Task MoveTopicAsync_OrdersTheMoversListAlone_AndStandsThroughWritesAndNewTopics()
    {
        var clock = ClockAt(2);
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-move", count: 4);

        (await MoveAsync(store, "agent-move", _asFran, topic: 0, after: 3)).ShouldNotBeNull().TopicId.ShouldBe("t-agent-move-0");
        (await MoveAsync(store, "agent-move", _asFran, topic: 1, after: null)).ShouldNotBeNull();

        // A write to a moved topic goes through the script that re-encodes its record.
        await store.AppendMessagesAsync(HistoryKey("agent-move", 600), [new ChatMessage(ChatRole.User, "back again")]);
        await store.MarkTopicReadAsync("home", "agent-move", 600, "t-agent-move-0", _laura.UserId);
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.SaveTopicAsync(Topic("t-agent-move-new", 650, "agent-move", clock.GetUtcNow()) with { Name = "new" });

        (await RankedAsync(store, "agent-move", _asFran)).ShouldBe(["new", "topic-1", "topic-3", "topic-0", "topic-2"]);
        (await RankedAsync(store, "agent-move", _asLaura)).ShouldBe(["new", "topic-3", "topic-2", "topic-1", "topic-0"]);
    }

    [Fact]
    public async Task GetRankedTopicPageAsync_PagesThroughAMovedList_LosingAndRepeatingNoRow()
    {
        var clock = ClockAt(3);
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-ranked-pages", count: 5);
        await MoveAsync(store, "agent-ranked-pages", _asFran, topic: 4, after: 1);

        var read = new List<string>();
        string? cursor = null;
        do
        {
            var page = await store.GetRankedTopicPageAsync("agent-ranked-pages", "default", _asFran, cursor, 2);
            cursor = page.NextCursor;
            // What stands past the cursor is beside the page, not on it.
            read.AddRange(page.Topics
                .Where(t => TopicPlace.Parse(cursor) is not { } end || t.Place.CompareTo(end) >= 0)
                .Select(t => t.Name));
        }
        while (cursor is not null);

        read.ShouldBe(["topic-3", "topic-2", "topic-1", "topic-4", "topic-0"]);
    }

    // The conversation answered while the page was away may stand anywhere: its badge is drawn off its topic.
    [Fact]
    public async Task GetRankedTopicPageAsync_TheFirstPage_CarriesTheTopicsLastWrittenTo_WhereverTheyStand()
    {
        var clock = ClockAt(4);
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-ranked-newest", count: 6);
        await store.AppendMessagesAsync(HistoryKey("agent-ranked-newest", 600), [new ChatMessage(ChatRole.User, "back again")]);

        var first = await store.GetRankedTopicPageAsync("agent-ranked-newest", "default", _anyone, null, 2);
        var second = await store.GetRankedTopicPageAsync("agent-ranked-newest", "default", _anyone, first.NextCursor, 2);

        first.Topics.Select(t => t.Name).ShouldBe(["topic-5", "topic-4", "topic-0"], ignoreOrder: true);
        second.Topics.Select(t => t.Name).ShouldBe(["topic-3", "topic-2"]);
    }

    [Fact]
    public async Task GetRankedTopicPageAsync_IsTheOrdinaryListTheViewerSees_FilteredAndWithTheSpacesListedBesideIt()
    {
        var clock = ClockAt(5);
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(10));
        const string agent = "agent-ranked-seen";
        await store.SaveTopicAsync(Topic("t-rs-aged", 610, agent, clock.GetUtcNow()) with { Name = "aged" });
        clock.Advance(TimeSpan.FromDays(11));
        TopicMetadata[] oldestFirst =
        [
            Owned("t-rs-laura", 611, "laura private", _laura, agent),
            Owned("t-rs-shared", 612, "laura shared", _laura, agent) with { Shared = true },
            Owned("t-rs-mine", 613, "mine", _fran, agent),
            Owned("t-rs-attic", 614, "attic", _fran, agent) with { SpaceSlug = "attic" },
            Owned("t-rs-put-away", 615, "put away", _fran, agent)
        ];
        foreach (var topic in oldestFirst)
        {
            await store.SaveTopicAsync(topic with { CreatedAt = clock.GetUtcNow() });
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        await store.SetTopicArchivedAsync("home", agent, 615, "t-rs-put-away", true);

        (await RankedAsync(store, agent, _asFran)).ShouldBe(["mine", "laura shared"]);
        (await RankedAsync(store, agent, _asFran, alsoSpaces: ["attic"])).ShouldBe(["attic", "mine", "laura shared"]);
        (await RankedAsync(store, agent, _asFran with { SeesAll = true }, filter: TopicFilter.Of(_laura.UserId)))
            .ShouldBe(["laura shared", "laura private"]);
    }

    [Fact]
    public async Task MoveTopicAsync_ToAfterATopicTheListLost_OrOfOneThatIsGone_ChangesNothing()
    {
        var clock = ClockAt(6);
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-move-lost", count: 3);
        await store.SetTopicArchivedAsync("home", "agent-move-lost", 602, "t-agent-move-lost-2", true);

        (await MoveAsync(store, "agent-move-lost", _asFran, topic: 0, after: 2)).ShouldBeNull();
        (await MoveAsync(store, "agent-move-lost", _asFran, topic: 9, after: 0)).ShouldBeNull();

        (await RankedAsync(store, "agent-move-lost", _asFran)).ShouldBe(["topic-1", "topic-0"]);
    }

    [Fact]
    public async Task MoveTopicAsync_IsNoWriteToTheConversation()
    {
        var clock = ClockAt(7);
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-move-ttl", count: 2);
        var key = "topic@home:agent-move-ttl:600:t-agent-move-ttl-0";
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync(key, TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromHours(1));

        var moved = (await MoveAsync(store, "agent-move-ttl", _asFran, topic: 0, after: null)).ShouldNotBeNull();

        moved.LastWriteAt.ShouldBe(moved.CreatedAt);
        (await db.KeyTimeToLiveAsync(key)).ShouldNotBeNull().ShouldBeLessThanOrEqualTo(TimeSpan.FromHours(1));
        (await store.GetTopicPageAsync("agent-move-ttl", "default", _asFran, null, 10)).Topics.Select(t => t.Name)
            .ShouldBe(["topic-1", "topic-0"], "its last write stands");
    }
}