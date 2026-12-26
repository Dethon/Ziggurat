using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Integration.StateManagers;

public partial class RedisThreadStateStoreTests
{
    // What a sandbox keeps of a conversation is removed once the conversation is no longer known, so
    // every way one exists without a history has to read as known: before its first turn has
    // written anything, as a topic nobody has written to yet, and after its history was cleared.
    [Fact]
    public async Task IsKnownAsync_AConversationNobodyEverHad_IsNot()
    {
        var store = NewStore();

        (await store.IsKnownAsync(new AgentKey($"9000:{Random.Shared.Next()}", "agent-known"))).ShouldBeFalse();
    }

    [Fact]
    public async Task IsKnownAsync_AHistory_IsKnown_UntilItIsDeleted()
    {
        var store = NewStore();
        var key = new AgentKey($"sched-{Guid.NewGuid():N}", "agent-known");
        await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.User, "hello")]);

        var withHistory = await store.IsKnownAsync(key);
        await store.DeleteAsync(key);

        withHistory.ShouldBeTrue();
        (await store.IsKnownAsync(key)).ShouldBeFalse();
    }

    [Fact]
    public async Task IsKnownAsync_AFirstTurnThatHasWrittenNothingYet_IsKnown()
    {
        var store = NewStore();
        var key = new AgentKey($"9001:{Random.Shared.Next()}", "agent-known");

        await store.MarkTurnInFlightAsync(key.ToString(), TimeSpan.FromMinutes(15));

        (await store.IsKnownAsync(key)).ShouldBeTrue();
    }

    [Fact]
    public async Task IsKnownAsync_ATopicNobodyWroteToYet_IsKnown_UntilItIsDeleted()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var topic = Topic($"t-known-{thread}", thread, "agent-known", DateTimeOffset.UtcNow);
        var key = new AgentKey($"{topic.ChatId}:{topic.ThreadId}", "agent-known");
        await store.SaveTopicAsync(topic);

        var saved = await store.IsKnownAsync(key);
        await store.DeleteTopicAsync(RedisThreadStateStore.HouseholdOf(topic), "agent-known", topic.ChatId, topic.TopicId);

        saved.ShouldBeTrue();
        (await store.IsKnownAsync(key)).ShouldBeFalse();
    }

    // A turn stopped by the deletion is still winding down when the history goes, and what it keeps
    // on its way out would bring the conversation back for a year with nobody able to open it.
    [Fact]
    public async Task DeleteAsync_WhatAStoppedTurnWritesOnItsWayOut_DoesNotBringTheConversationBack()
    {
        var store = NewStore();
        var key = new AgentKey($"9002:{Random.Shared.Next()}", "agent-known");
        await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.User, "hello")]);
        await store.MarkTurnInFlightAsync(key.ToString(), TimeSpan.FromMinutes(15));

        await store.DeleteAsync(key);
        var atOnce = await store.IsKnownAsync(key);
        await store.MarkTurnInFlightAsync(key.ToString(), TimeSpan.FromMinutes(15));
        await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.Assistant, "half a rep")]);

        atOnce.ShouldBeFalse();
        (await store.IsKnownAsync(key)).ShouldBeFalse();
        (await store.ExistsAsync(key.ToString())).ShouldBeFalse();
    }

    // A conversation made again under the id of a deleted one is a conversation like any other.
    [Fact]
    public async Task DeleteAsync_AConversationMadeAgainUnderTheSameId_KeepsWhatItIsTold()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var topic = Topic($"t-again-{thread}", thread, "agent-known", DateTimeOffset.UtcNow);
        var key = new AgentKey($"{topic.ChatId}:{topic.ThreadId}", "agent-known");
        await store.DeleteAsync(key);

        await store.SaveTopicAsync(topic);
        await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.User, "hello again")]);

        (await store.ExistsAsync(key.ToString())).ShouldBeTrue();
    }

    // A cleared conversation goes on under the same id, and on a channel with no topics nothing else
    // says so: clearing leaves it known for as long as its history would have been, and deleting
    // it afterwards takes that with it.
    [Fact]
    public async Task ClearAsync_TakesTheHistory_AndLeavesTheConversationKnown_UntilItIsDeleted()
    {
        var store = NewStore();
        var key = new AgentKey($"tg-{Guid.NewGuid():N}", "agent-known");
        await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.User, "hello")]);

        await store.ClearAsync(key);
        var history = await store.ExistsAsync(key.ToString());
        var cleared = await store.IsKnownAsync(key);
        var kept = await redisFixture.Connection.GetDatabase().KeyTimeToLiveAsync(RedisThreadStateStore.ClearedKey(key.ToString()));
        await store.DeleteAsync(key);

        history.ShouldBeFalse();
        cleared.ShouldBeTrue();
        kept!.Value.ShouldBeInRange(TimeSpan.FromDays(364), TimeSpan.FromDays(365));
        (await store.IsKnownAsync(key)).ShouldBeFalse();
    }

    // Archived by age is a place in the index, never a stored state: the cutoff moves with the clock.
    [Fact]
    public async Task GetTopicPageAsync_ATopicOlderThanTheArchiveHorizon_LeavesTheOrdinaryList()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        await store.SaveTopicAsync(Topic("t-fresh", 610, "agent-archive", clock.GetUtcNow()));
        await store.SaveTopicAsync(Topic("t-stale", 611, "agent-archive", clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromDays(31));
        await store.AppendMessagesAsync(
            HistoryKey("agent-archive", 610), [new ChatMessage(ChatRole.User, "still here")]);

        var ordinary = await store.GetTopicPageAsync("agent-archive", "default", _anyone, null, 10);
        var archived = await store.GetTopicPageAsync("agent-archive", "default", _anyone, null, 10, archived: true);

        ordinary.Topics.Select(t => t.TopicId).ShouldBe(["t-fresh"]);
        archived.Topics.Select(t => t.TopicId).ShouldBe(["t-stale"]);
    }

    [Fact]
    public async Task GetTopicPageAsync_TheArchivedRange_PagesLikeTheOrdinaryOne()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 3, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        await SeedTopicsAsync(store, clock, "agent-archive-page", count: 3);

        clock.Advance(TimeSpan.FromDays(31));

        var first = await store.GetTopicPageAsync(
            "agent-archive-page", "default", _anyone, null, 2, archived: true);
        var second = await store.GetTopicPageAsync(
            "agent-archive-page", "default", _anyone, first.NextCursor, 2, archived: true);

        first.Topics.Select(t => t.Name).ShouldBe(["topic-2", "topic-1"]);
        second.Topics.Select(t => t.Name).ShouldBe(["topic-0"]);
    }

    // Archived by hand, a topic keeps its last write, so neither its order nor its purge moves.
    [Fact]
    public async Task SetTopicArchivedAsync_MovesTheTopicToTheArchive_AndBack()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 4, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        const string agent = "agent-by-hand";
        await store.SaveTopicAsync(Topic("t-done", 900, agent, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.SaveTopicAsync(Topic("t-open", 901, agent, clock.GetUtcNow()));
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync($"topic@home:{agent}:900:t-done", TimeSpan.FromDays(10));

        var archived = await store.SetTopicArchivedAsync("home", agent, 900, "t-done", archived: true);

        archived.ShouldNotBeNull().ArchivedByHand.ShouldBeTrue();
        (await ListedAsync(store, agent)).ShouldBe(["t-open"]);
        (await ListedAsync(store, agent, archived: true)).ShouldBe(["t-done"]);
        (await db.KeyTimeToLiveAsync($"topic@home:{agent}:900:t-done"))!.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(10));

        var restored = await store.SetTopicArchivedAsync("home", agent, 900, "t-done", archived: false);

        restored.ShouldNotBeNull().ArchivedByHand.ShouldBeFalse();
        (await ListedAsync(store, agent)).ShouldBe(["t-open", "t-done"]);
        (await ListedAsync(store, agent, archived: true)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SetTopicArchivedAsync_ATopicThatIsGone_ArchivesNothing()
    {
        var store = NewStore();

        (await store.SetTopicArchivedAsync("home", "agent-by-hand-gone", 902, "t-never", archived: true)).ShouldBeNull();

        (await ListedAsync(store, "agent-by-hand-gone", archived: true)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AppendMessagesAsync_ToATopicArchivedByHand_ReturnsItToTheOrdinaryList()
    {
        var store = NewStore();
        const string agent = "agent-by-hand-write";
        await store.SaveTopicAsync(Topic("t-back", 903, agent, DateTimeOffset.UtcNow));
        await store.SetTopicArchivedAsync("home", agent, 903, "t-back", archived: true);
        (await ListedAsync(store, agent, archived: true)).ShouldBe(["t-back"]);

        await store.AppendMessagesAsync(HistoryKey(agent, 903), [new ChatMessage(ChatRole.User, "one more thing")]);

        (await ListedAsync(store, agent)).ShouldBe(["t-back"]);
        (await ListedAsync(store, agent, archived: true)).ShouldBeEmpty();
        (await store.GetTopicAsync("home", agent, 903, "t-back"))!.ArchivedByHand.ShouldBeFalse();
    }

    // A rename, a share, a read and a rewrite are not writes. A WebChat chat id is a 63-bit hash, which
    // the scripts must not round.
    [Fact]
    public async Task ATopicArchivedByHand_StaysArchived_ThroughWhatIsNotAWrite()
    {
        var store = NewStore();
        const string agent = "agent-by-hand-kept";
        const long chatId = 6917529027641081857;
        await store.SaveTopicAsync(Topic("t-kept", chatId, agent, DateTimeOffset.UtcNow));
        await store.AppendMessagesAsync(HistoryKey(agent, chatId), [new ChatMessage(ChatRole.User, "hello")]);

        var archived = await store.SetTopicArchivedAsync("home", agent, chatId, "t-kept", archived: true);
        archived.ShouldNotBeNull().ChatId.ShouldBe(chatId);
        await store.SetTopicNameAsync("home", agent, chatId, "t-kept", "Renamed");
        await store.MarkTopicReadAsync("home", agent, chatId, "t-kept", _anyone.UserId);
        var entryId = (await store.GetHistoryAsync(agent, chatId, 0))[0].EntryId!;
        (await store.RewriteAsync(HistoryKey(agent, chatId), new CutFrom(entryId, entryId))).ShouldBeOfType<Rewritten>();

        (await ListedAsync(store, agent)).ShouldBeEmpty();
        (await ListedAsync(store, agent, archived: true)).ShouldBe(["t-kept"]);
    }

    // The pick is the conversation's, set beside what the agent host stamps on every write: neither
    // may cost the other its fields, and the scripts must not round the 63-bit chat id.
    [Fact]
    public async Task SetTopicConfigAsync_KeepsThePick_ThroughWritesReadsAndArchiving()
    {
        var store = NewStore();
        const string agent = "agent-picked";
        const long chatId = 6917529027641081859;
        await store.SaveTopicAsync(Topic("t-picked", chatId, agent, DateTimeOffset.UtcNow));
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync($"topic@home:{agent}:{chatId}:t-picked", TimeSpan.FromDays(10));
        var pick = new AgentConfigPatch { Model = "z-ai/glm-5.2", ReasoningEffort = "high" };

        var picked = await store.SetTopicConfigAsync("home", agent, chatId, "t-picked", pick);

        picked.ShouldNotBeNull().ConfigPatch.ShouldBe(pick);
        picked.ChatId.ShouldBe(chatId);
        (await db.KeyTimeToLiveAsync($"topic@home:{agent}:{chatId}:t-picked"))!.Value
            .ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(10));

        await store.AppendMessagesAsync(HistoryKey(agent, chatId), [new ChatMessage(ChatRole.User, "hello")]);
        await store.MarkTopicReadAsync("home", agent, chatId, "t-picked", _anyone.UserId);
        await store.SetTopicArchivedAsync("home", agent, chatId, "t-picked", archived: true);

        var stored = (await store.GetTopicAsync("home", agent, chatId, "t-picked")).ShouldNotBeNull();
        stored.ConfigPatch.ShouldBe(pick);
        stored.MessageCount.ShouldBe(1);
    }

    [Fact]
    public async Task SetTopicConfigAsync_Nothing_GoesBackToTheAgentsOwn()
    {
        var store = NewStore();
        const string agent = "agent-unpicked";
        await store.SaveTopicAsync(Topic("t-unpicked", 920, agent, DateTimeOffset.UtcNow) with
        {
            ConfigPatch = new AgentConfigPatch { Model = "z-ai/glm-5.2" }
        });

        var cleared = await store.SetTopicConfigAsync("home", agent, 920, "t-unpicked", null);

        cleared.ShouldNotBeNull().ConfigPatch.ShouldBeNull();
        (await store.GetTopicAsync("home", agent, 920, "t-unpicked"))!.ConfigPatch.ShouldBeNull();
    }

    [Fact]
    public async Task SetTopicConfigAsync_ATopicThatIsGone_IsNotMade()
    {
        var store = NewStore();

        (await store.SetTopicConfigAsync("home", "agent-picked-gone", 921, "t-never", new AgentConfigPatch { Model = "m" }))
            .ShouldBeNull();
        (await store.GetTopicAsync("home", "agent-picked-gone", 921, "t-never")).ShouldBeNull();
    }

    // One list even when a topic archived by hand is newer than the horizon.
    [Fact]
    public async Task GetTopicPageAsync_TheArchive_PagesThoseArchivedByHandAndByAgeAsOneList()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 5, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        const string agent = "agent-by-hand-paged";

        async Task saveAsync(string topicId, long chatId, string slug = "default")
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await store.SaveTopicAsync(Topic(topicId, chatId, agent, clock.GetUtcNow()) with { SpaceSlug = slug });
        }

        await saveAsync("t-aged-1", 910);
        await saveAsync("t-old-by-hand", 911);
        await saveAsync("t-aged-2", 912, "attic");
        clock.Advance(TimeSpan.FromDays(31));
        await saveAsync("t-by-hand-1", 913);
        await saveAsync("t-current", 914);
        await saveAsync("t-by-hand-2", 915, "attic");
        await store.SetTopicArchivedAsync("home", agent, 911, "t-old-by-hand", archived: true);
        await store.SetTopicArchivedAsync("home", agent, 913, "t-by-hand-1", archived: true);
        await store.SetTopicArchivedAsync("home", agent, 915, "t-by-hand-2", archived: true);

        List<string> read = [];
        string? cursor = null;
        do
        {
            var page = await store.GetTopicPageAsync(
                agent, "default", _anyone, cursor, 2, archived: true, alsoSpaces: ["attic"]);
            read.AddRange(page.Topics.Select(t => t.TopicId));
            cursor = page.NextCursor;
        } while (cursor is not null && read.Count < 20);

        read.ShouldBe(["t-by-hand-2", "t-by-hand-1", "t-aged-2", "t-old-by-hand", "t-aged-1"]);
        (await ListedAsync(store, agent)).ShouldBe(["t-current"]);
    }

    // Past the horizon age alone keeps it archived, so the row offers no way back but writing in it.
    [Fact]
    public async Task GetTopicPageAsync_ATopicArchivedByHandAndThenOld_IsArchivedByItsAgeAlone()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 6, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        const string agent = "agent-by-hand-old";
        await store.SaveTopicAsync(Topic("t-old", 920, agent, clock.GetUtcNow()));
        await store.SetTopicArchivedAsync("home", agent, 920, "t-old", archived: true);
        (await store.GetTopicPageAsync(agent, "default", _anyone, null, 10, archived: true))
            .Topics.Single().ArchivedByHand.ShouldBeTrue();

        clock.Advance(TimeSpan.FromDays(31));

        (await store.GetTopicPageAsync(agent, "default", _anyone, null, 10, archived: true))
            .Topics.Single().ArchivedByHand.ShouldBeFalse();
    }

    [Fact]
    public async Task ATopicArchivedByHand_IsDeletedFromTheArchiveToo()
    {
        var store = NewStore();
        const string agent = "agent-by-hand-deleted";
        await store.SaveTopicAsync(Topic("t-gone", 921, agent, DateTimeOffset.UtcNow));
        await store.SetTopicArchivedAsync("home", agent, 921, "t-gone", archived: true);
        (await ListedAsync(store, agent, archived: true)).ShouldBe(["t-gone"]);

        await store.DeleteTopicAsync("home", agent, 921, "t-gone");

        (await redisFixture.Connection.GetDatabase()
            .KeyExistsAsync(RedisThreadStateStore.ArchivedByHandKey("home", agent, "default"))).ShouldBeFalse();
    }

    [Fact]
    public async Task GetTopicPageAsync_TrimsThoseArchivedByHandBelowThePurgeCutoff()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 2, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30), purgeHorizon: TimeSpan.FromDays(60));
        const string agent = "agent-by-hand-purged";
        await store.SaveTopicAsync(Topic("t-purged", 922, agent, clock.GetUtcNow()));
        await store.SetTopicArchivedAsync("home", agent, 922, "t-purged", archived: true);
        (await ListedAsync(store, agent, archived: true)).ShouldBe(["t-purged"]);

        clock.Advance(TimeSpan.FromDays(61));
        await store.GetTopicPageAsync(agent, "default", _anyone, null, 10);

        (await redisFixture.Connection.GetDatabase()
            .KeyExistsAsync(RedisThreadStateStore.ArchivedByHandKey("home", agent, "default"))).ShouldBeFalse();
    }

    [Fact]
    public async Task SpacesHoldingTopicsAsync_ASpaceWithOnlyTopicsArchivedByHand_IsHeld()
    {
        var store = NewStore();
        var household = $"home-{Guid.NewGuid():N}";
        await store.SaveTopicAsync(Topic("t-attic", 923, "agent-by-hand-held", DateTimeOffset.UtcNow)
            with
        { SpaceSlug = "attic", TenantId = household });
        (await store.SetTopicArchivedAsync(household, "agent-by-hand-held", 923, "t-attic", archived: true)).ShouldNotBeNull();

        (await store.SpacesHoldingTopicsAsync(household)).ShouldBe(["attic"]);
    }

    // Expiry leaves index members behind below the archive horizon, where nothing reads; the score is
    // the last write, so one range removal below the purge cutoff takes them.
    [Fact]
    public async Task GetTopicPageAsync_TrimsIndexEntriesBelowThePurgeCutoff()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30), purgeHorizon: TimeSpan.FromDays(60));
        await store.SaveTopicAsync(Topic("t-purged", 630, "agent-purge", clock.GetUtcNow()));
        var indexKey = "topics@home:agent-purge:default";
        (await redisFixture.Connection.GetDatabase().SortedSetLengthAsync(indexKey)).ShouldBe(1);

        clock.Advance(TimeSpan.FromDays(61));
        await store.GetTopicPageAsync("agent-purge", "default", _anyone, null, 10);

        (await redisFixture.Connection.GetDatabase().SortedSetLengthAsync(indexKey)).ShouldBe(0);
    }

    // A mark-read that reset the TTL would keep the record and its search document alive past the
    // history they describe.
    [Fact]
    public async Task MarkTopicReadAsync_LeavesTheTopicsExpiryWhereItWas()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-keep", 680, "agent-keep", DateTimeOffset.UtcNow));
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync("topic@home:agent-keep:680:t-keep", TimeSpan.FromDays(10));

        await store.MarkTopicReadAsync("home", "agent-keep", 680, "t-keep", _anyone.UserId);

        var ttl = await db.KeyTimeToLiveAsync("topic@home:agent-keep:680:t-keep");
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(10));
    }

    [Fact]
    public async Task SetTopicNameAsync_DoesNotExtendTheTopicsLife()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-rename", 681, "agent-keep", DateTimeOffset.UtcNow));
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync("topic@home:agent-keep:681:t-rename", TimeSpan.FromDays(10));

        await store.SetTopicNameAsync("home", "agent-keep", 681, "t-rename", "Renamed");

        var ttl = await db.KeyTimeToLiveAsync("topic@home:agent-keep:681:t-rename");
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(10));
        (await store.GetTopicAsync("home", "agent-keep", 681, "t-rename"))!.Name.ShouldBe("Renamed");
    }

    // A reply can land between the page asking and the store being told: saved whole, the topic went back to what it
    // was before the reply, unread count, place in the list and purge date with it.
    [Fact]
    public async Task ANameOrASharing_TouchesNothingElseOfTheRecord()
    {
        var store = NewStore();
        const string agent = "agent-fields";
        const long chatId = 6917529027641081861;
        await store.SaveTopicAsync(Topic("t-fields", chatId, agent, DateTimeOffset.UtcNow));
        await store.AppendMessagesAsync(HistoryKey(agent, chatId), [new ChatMessage(ChatRole.User, "hello")]);
        var before = (await store.GetTopicAsync("home", agent, chatId, "t-fields")).ShouldNotBeNull();

        var renamed = await store.SetTopicNameAsync("home", agent, chatId, "t-fields", "Cena del \"sábado\" 7/3");
        var shared = await store.SetTopicSharedAsync("home", agent, chatId, "t-fields", true);

        renamed.ShouldBe(before with { Name = "Cena del \"sábado\" 7/3" });
        shared.ShouldBe(renamed! with { Shared = true });
        (await store.GetTopicAsync("home", agent, chatId, "t-fields")).ShouldBe(shared);
        (await store.SetTopicNameAsync("home", agent, chatId, "t-never", "x")).ShouldBeNull();
    }

    [Fact]
    public async Task GetTopicAsync_ReturnsWhatWasSaved_AndNullForATopicNeverSaved()
    {
        var store = NewStore();
        var topic = Topic("t-get", 670, "agent-get", DateTimeOffset.UtcNow);
        await store.SaveTopicAsync(topic);

        (await store.GetTopicAsync("home", "agent-get", 670, "t-get")).ShouldBe(topic);
        (await store.GetTopicAsync("home", "agent-get", 670, "t-never")).ShouldBeNull();
    }

    [Fact]
    public async Task SaveTopicAsync_SetsTheTopicToExpireOnThePurgeHorizon()
    {
        var store = NewStore(purgeHorizon: TimeSpan.FromDays(365));
        await store.SaveTopicAsync(Topic("t-ttl", 640, "agent-ttl", DateTimeOffset.UtcNow));

        var ttl = await redisFixture.Connection.GetDatabase()
            .KeyTimeToLiveAsync("topic@home:agent-ttl:640:t-ttl");

        ttl.ShouldNotBeNull();
        ttl!.Value.ShouldBeGreaterThan(TimeSpan.FromDays(364));
    }
}