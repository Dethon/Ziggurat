using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Integration.StateManagers;

public partial class RedisThreadStateStoreTests
{
    [Fact]
    public async Task GetTopicPageAsync_AnotherHouseholdsTopicsInTheSameSpace_AreNotListed()
    {
        var store = NewStore();
        var now = DateTimeOffset.UtcNow;
        await store.SaveTopicAsync(new TopicMetadata("t-h-ours", 310, 0, "agent-households", "Ours", now, now, TenantId: "home"));
        await store.SaveTopicAsync(new TopicMetadata("t-h-away", 311, 0, "agent-households", "Theirs", now, now,
            TenantId: "away", Shared: true));

        var listed = (await store.GetTopicPageAsync("agent-households", "default", _anyone, null, 10)).Topics;
        var listedAway = (await store.GetTopicPageAsync("agent-households", "default", new TopicViewer("laura", "away"), null, 10)).Topics;

        listed.Select(t => t.TopicId).ShouldBe(["t-h-ours"]);
        listedAway.Select(t => t.TopicId).ShouldBe(["t-h-away"]);
        (await store.GetTopicAsync("home", "agent-households", 311, "t-h-away")).ShouldBeNull();
        (await store.GetTopicAsync("away", "agent-households", 311, "t-h-away")).ShouldNotBeNull();
    }

    // A conversation's id is the same whichever household holds it; its topic says whose it is.
    [Fact]
    public async Task AppendMessagesAsync_StampsATopicInItsOwnHousehold()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-h-stamp", 312, 4, "agent-households-stamp", "Theirs", DateTimeOffset.UtcNow, null, TenantId: "away"));

        await store.AppendMessagesAsync(
            HistoryKey("agent-households-stamp", 312, 4), [new ChatMessage(ChatRole.User, "is the gin ready")]);

        var held = (await store.GetTopicByChatIdAndThreadIdAsync("agent-households-stamp", 312, 4)).ShouldNotBeNull();
        held.TenantId.ShouldBe("away");
        held.MessageCount.ShouldBe(1);
    }

    [Fact]
    public async Task GetTopicPageAsync_FiltersBySpaceSlug()
    {
        var store = NewStore();
        var now = DateTimeOffset.UtcNow;

        await store.SaveTopicAsync(new TopicMetadata("t-s1", 300, 0, "agent-slug", "Space1", now, null,
            SpaceSlug: "space-a", TenantId: "home"));
        await store.SaveTopicAsync(new TopicMetadata("t-s2", 301, 0, "agent-slug", "Space2", now, null,
            SpaceSlug: "space-b", TenantId: "home"));

        var filtered = (await store.GetTopicPageAsync("agent-slug", "space-a", _anyone, null, 10)).Topics;

        filtered.ShouldContain(t => t.TopicId == "t-s1");
        filtered.ShouldNotContain(t => t.TopicId == "t-s2");
    }

    [Fact]
    public async Task GetTopicPageAsync_AlsoListingAnotherSpace_PagesBothAsOneListByLastWrite()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        foreach (var (topicId, slug) in new[] { ("t-m-0", "default"), ("t-m-1", "attic"), ("t-m-2", "default"), ("t-m-3", "attic") })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await store.SaveTopicAsync(new TopicMetadata(topicId, 320, 0, "agent-merge", topicId, clock.GetUtcNow(), clock.GetUtcNow(),
                SpaceSlug: slug, TenantId: "home"));
        }

        var first = await store.GetTopicPageAsync("agent-merge", "default", _anyone, null, 3, alsoSpaces: ["attic"]);
        var second = await store.GetTopicPageAsync("agent-merge", "default", _anyone, first.NextCursor, 3, alsoSpaces: ["attic"]);

        first.Topics.Select(t => t.TopicId).ShouldBe(["t-m-3", "t-m-2", "t-m-1"]);
        second.Topics.Select(t => t.TopicId).ShouldBe(["t-m-0"]);
        second.NextCursor.ShouldBeNull();
        (await store.GetTopicPageAsync("agent-merge", "default", _anyone, null, 10)).Topics.Select(t => t.TopicId)
            .ShouldBe(["t-m-2", "t-m-0"], "a space alone lists its own");
    }

    // How the hub finds the spaces a household removed that still hold topics.
    [Fact]
    public async Task SpacesHoldingTopicsAsync_NamesEverySpaceTheHouseholdsTopicsAreIn()
    {
        var store = NewStore();
        var household = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        await store.SaveTopicAsync(new TopicMetadata("t-held-1", 330, 0, "agent-held", "One", now, now, SpaceSlug: "attic", TenantId: household));
        await store.SaveTopicAsync(new TopicMetadata("t-held-2", 331, 0, "agent-held-too", "Two", now, now, SpaceSlug: "default", TenantId: household));
        await store.SaveTopicAsync(new TopicMetadata("t-held-3", 332, 0, "agent-held", "Away", now, now, SpaceSlug: "cellar", TenantId: "away"));

        (await store.SpacesHoldingTopicsAsync(household)).ShouldBe(["attic", "default"], ignoreOrder: true);
    }

    // The index is the list: a record nothing indexed does not exist, so no scan backs it up.
    [Fact]
    public async Task GetTopicPageAsync_ATopicRecordThatWasNeverIndexed_IsNotListed()
    {
        var store = NewStore();
        await WriteTopicRecordDirectlyAsync(new TopicMetadata(
            "t-unindexed", 520, 0, "agent-unindexed", "Ghost", DateTimeOffset.UtcNow, null, TenantId: "home"));

        ((await store.GetTopicPageAsync("agent-unindexed", "default", _anyone, null, 10)).Topics).ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteTopicAsync_RemovesTheTopicFromTheIndex()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-gone", 530, 0, "agent-delete", "Going", DateTimeOffset.UtcNow, null, TenantId: "home"));

        await store.DeleteTopicAsync("home", "agent-delete", 530, "t-gone");

        ((await store.GetTopicPageAsync("agent-delete", "default", _anyone, null, 10)).Topics).ShouldBeEmpty();
    }

    // Deciding the cursor on rows rather than index members would stop the list short.
    [Fact]
    public async Task GetTopicPageAsync_AnIndexMemberWhoseRecordIsGone_DoesNotEndTheRange()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 5, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-dangling", count: 4);

        // The record alone, the way key expiry leaves it: the member stays in the index.
        await redisFixture.Connection.GetDatabase()
            .KeyDeleteAsync("topic@home:agent-dangling:601:t-agent-dangling-1");

        var first = await store.GetTopicPageAsync("agent-dangling", "default", _anyone, null, 2);
        var second = await store.GetTopicPageAsync("agent-dangling", "default", _anyone, first.NextCursor, 2);

        first.NextCursor.ShouldNotBeNull();
        second.Topics.Select(t => t.Name).ShouldBe(["topic-0"]);
    }

    [Fact]
    public async Task GetTopicPageAsync_ReturnsOnePageAndACursorForTheNext()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-page", count: 5);

        var first = await store.GetTopicPageAsync("agent-page", "default", _anyone, cursor: null, pageSize: 2);

        first.Topics.Select(t => t.Name).ShouldBe(["topic-4", "topic-3"]);
        first.NextCursor.ShouldNotBeNull();

        var second = await store.GetTopicPageAsync("agent-page", "default", _anyone, first.NextCursor, pageSize: 2);
        second.Topics.Select(t => t.Name).ShouldBe(["topic-2", "topic-1"]);

        var third = await store.GetTopicPageAsync("agent-page", "default", _anyone, second.NextCursor, pageSize: 2);
        third.Topics.Select(t => t.Name).ShouldBe(["topic-0"]);
        third.NextCursor.ShouldBeNull();
    }

    [Fact]
    public async Task GetTopicPageAsync_PassesOverAnotherPersonsPrivateTopics_AndStillFillsThePage()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 3, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        TopicMetadata[] oldestFirst =
        [
            Owned("t-mine-old", 801, "mine old", _fran),
            Owned("t-shared", 802, "laura shared", _laura) with { Shared = true },
            Owned("t-laura-1", 803, "laura private 1", _laura),
            Topic("t-legacy", 804, "agent-private", clock.GetUtcNow()) with { Name = "nobody's" },
            Owned("t-laura-2", 805, "laura private 2", _laura),
            Owned("t-laura-3", 806, "laura private 3", _laura),
            Owned("t-mine-new", 807, "mine new", _fran)
        ];
        foreach (var topic in oldestFirst)
        {
            await store.SaveTopicAsync(topic with { CreatedAt = clock.GetUtcNow(), LastMessageAt = null });
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        var first = await store.GetTopicPageAsync("agent-private", "default", _asFran, null, 2);
        var second = await store.GetTopicPageAsync("agent-private", "default", _asFran, first.NextCursor, 2);
        var third = await store.GetTopicPageAsync("agent-private", "default", _asFran, second.NextCursor, 2);

        first.Topics.Select(t => t.TopicId).ShouldBe(["t-mine-new", "t-legacy"]);
        second.Topics.Select(t => t.TopicId).ShouldBe(["t-shared", "t-mine-old"]);
        third.Topics.ShouldBeEmpty();
        third.NextCursor.ShouldBeNull();
    }

    [Fact]
    public async Task GetTopicPageAsync_SomeoneWhoSeesAll_ListsEveryTopicOfTheirHouseholdAndNoOtherOne()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 4, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await store.SaveTopicAsync(Owned("t-laura", 811, "laura private", _laura, "agent-sees-all") with { CreatedAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.SaveTopicAsync(Owned("t-elsewhere", 812, "another household", new Account("away", "stranger"), "agent-sees-all")
            with
        { Shared = true, CreatedAt = clock.GetUtcNow() });

        var page = await store.GetTopicPageAsync(
            "agent-sees-all", "default", _asFran with { SeesAll = true }, null, 10);

        page.Topics.Select(t => t.TopicId).ShouldBe(["t-laura"]);
    }

    // Someone who sees all reads "mine" by default.
    [Fact]
    public async Task GetTopicPageAsync_Filtered_ListsWhatTheFilterAdmitsAndStillFillsThePage()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 5, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        TopicMetadata[] oldestFirst =
        [
            Owned("t-f-mine", 821, "mine", _fran, "agent-filtered"),
            Owned("t-f-shared", 822, "laura shared", _laura, "agent-filtered") with { Shared = true },
            Owned("t-f-laura-1", 823, "laura private 1", _laura, "agent-filtered"),
            Owned("t-f-laura-2", 824, "laura private 2", _laura, "agent-filtered"),
            Owned("t-f-laura-3", 825, "laura private 3", _laura, "agent-filtered")
        ];
        foreach (var topic in oldestFirst)
        {
            await store.SaveTopicAsync(topic with { CreatedAt = clock.GetUtcNow(), LastMessageAt = null });
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        var seesAll = _asFran with { SeesAll = true };
        var mine = await store.GetTopicPageAsync("agent-filtered", "default", seesAll, null, 2, filter: TopicFilter.Mine);
        var lauras = await store.GetTopicPageAsync(
            "agent-filtered", "default", seesAll, null, 10, filter: TopicFilter.Of(_laura.UserId));

        mine.Topics.Select(t => t.TopicId).ShouldBe(["t-f-shared", "t-f-mine"]);
        lauras.Topics.Select(t => t.TopicId).ShouldBe(["t-f-laura-3", "t-f-laura-2", "t-f-laura-1", "t-f-shared"]);
    }

    // A cursor of the score alone with an exclusive stop would lose a tied row a page break split off,
    // for good: paging only fetches backwards.
    [Fact]
    public async Task GetTopicPageAsync_TopicsTiedOnTheSameMillisecond_SurviveAPageBoundary()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 7, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        var when = clock.GetUtcNow();
        await store.SaveTopicAsync(new TopicMetadata("t-tied-a", 700, 0, "agent-tied", "tied-a", when, when, TenantId: "home"));
        await store.SaveTopicAsync(new TopicMetadata("t-tied-b", 701, 0, "agent-tied", "tied-b", when, when, TenantId: "home"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.SaveTopicAsync(new TopicMetadata(
            "t-top", 702, 0, "agent-tied", "top", clock.GetUtcNow(), clock.GetUtcNow(), TenantId: "home"));

        var first = await store.GetTopicPageAsync("agent-tied", "default", _anyone, null, 2);
        var second = await store.GetTopicPageAsync("agent-tied", "default", _anyone, first.NextCursor, 2);

        first.Topics.Select(t => t.TopicId).ShouldBe(["t-top", "t-tied-b"]);
        second.Topics.Select(t => t.TopicId).ShouldBe(["t-tied-a"]);
    }

    [Fact]
    public async Task GetTopicPageAsync_ATopicWrittenToAfterBeingPagedPast_MovesToTheTop()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 2, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await SeedTopicsAsync(store, clock, "agent-bump", count: 3);

        clock.Advance(TimeSpan.FromHours(1));
        await store.AppendMessagesAsync(
            HistoryKey("agent-bump", 600), [new ChatMessage(ChatRole.User, "back again")]);

        var page = await store.GetTopicPageAsync("agent-bump", "default", _anyone, cursor: null, pageSize: 3);

        page.Topics.Select(t => t.Name).ShouldBe(["topic-0", "topic-2", "topic-1"]);
    }
}