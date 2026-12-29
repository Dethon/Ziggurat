using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.StateManagers;

// Search runs on the server so it covers conversations the client never loaded, which is the
// whole reason the sidebar's own filter over loaded rows had to go: once the list is paged, that
// filter can only ever find the first page.
[Trait("Category", "Integration")]
public class TopicSearchDocumentsTests(TopicSearchFixture redis) : IClassFixture<TopicSearchFixture>
{
    // Every test's own agent id, so classes sharing this database do not answer each other's
    // searches.
    private readonly string _agentId = $"agent-search-{Guid.NewGuid():N}";

    private RedisThreadStateStore NewStore(TimeProvider? time = null, TimeSpan? archiveHorizon = null) =>
        new(redis.Connection,
            new RetentionSettings
            {
                PurgeHorizon = TimeSpan.FromDays(365),
                ArchiveHorizon = archiveHorizon ?? TimeSpan.FromDays(182)
            },
            time ?? TimeProvider.System);

    // A search is the searcher's household's: another household's topic saying the same words, in a
    // space of the same name and with the same agent, is never a hit, shared or not.
    [Fact]
    public async Task SearchTopicsAsync_ReturnsOnlyTheSearchersHouseholdsTopics()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-ours", 790, "Damson gin"));
        await store.SaveTopicAsync(Topic("t-away", 791, "Damson gin") with { TenantId = "away", Shared = true });

        var found = await store.SearchTopicsAsync(_agentId, "default", _anyone, "damson", null, 10);
        var foundAway = await store.SearchTopicsAsync(_agentId, "default", new TopicViewer("laura", "away"), "damson", null, 10);

        found.Topics.Select(t => t.TopicId).ShouldBe(["t-ours"]);
        foundAway.Topics.Select(t => t.TopicId).ShouldBe(["t-away"]);
    }

    [Fact]
    public async Task SearchTopicsAsync_MatchesTheTopicName()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-1", 700, "Planting the tomatoes"));
        await store.SaveTopicAsync(Topic("t-2", 701, "Rewiring the shed"));

        var found = await store.SearchTopicsAsync(_agentId, "default", _anyone, "tomatoes", null, 10);

        found.Topics.Select(t => t.TopicId).ShouldBe(["t-1"]);
    }

    // A side chat is reached through its parent alone.
    [Fact]
    public async Task SearchTopicsAsync_PassesOverASideChat_ByItsNameAndByWhatWasSaidInIt()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-aside", 792, "Medlar jelly") with { SideOf = new SideChatOf("t-main", "1:0", null) });
        await store.AppendMessagesAsync(
            new AgentKey("792:0", _agentId).ToString(), [new ChatMessage(ChatRole.User, "bletted medlar")]);
        await store.SetTopicNameAsync("home", _agentId, 792, "t-aside", "Medlar cheese");

        (await store.SearchTopicsAsync(_agentId, "default", _anyone, "medlar", null, 10)).Topics.ShouldBeEmpty();
    }

    // The way into the archive: once six months of conversations are behind a filter, remembering
    // the title is not how anyone finds them.
    [Fact]
    public async Task SearchTopicsAsync_SpansTheOrdinaryAndArchivedRanges()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        await store.SaveTopicAsync(Topic("t-old", 710, "Ancient greenhouse notes", clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromDays(31));
        await store.SaveTopicAsync(Topic("t-new", 711, "Fresh greenhouse notes", clock.GetUtcNow()));

        (await store.GetTopicPageAsync(_agentId, "default", _anyone, null, 10))
            .Topics.Select(t => t.TopicId).ShouldBe(["t-new"]);

        var found = await store.SearchTopicsAsync(_agentId, "default", _anyone, "greenhouse", null, 10);

        found.Topics.Select(t => t.TopicId).ShouldBe(["t-new", "t-old"]);
    }

    // Two hits written the same millisecond share a score, and the tie can straddle a page break.
    // A cursor of the score alone with an exclusive bound loses the rest of the tied run.
    [Fact]
    public async Task SearchTopicsAsync_HitsTiedOnTheSameMillisecond_SurviveAPageBoundary()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 3, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        var when = clock.GetUtcNow();
        await store.SaveTopicAsync(Topic("t-tie-0", 770, "Compost heap zero", when));
        await store.SaveTopicAsync(Topic("t-tie-1", 771, "Compost heap one", when));
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.SaveTopicAsync(Topic("t-tie-2", 772, "Compost heap two", clock.GetUtcNow()));

        var first = await store.SearchTopicsAsync(_agentId, "default", _anyone, "compost", null, 2);
        var second = await store.SearchTopicsAsync(_agentId, "default", _anyone, "compost", first.NextCursor, 2);

        first.Topics.First().TopicId.ShouldBe("t-tie-2");
        first.Topics.Concat(second.Topics).Select(t => t.TopicId)
            .ShouldBe(["t-tie-0", "t-tie-1", "t-tie-2"], ignoreOrder: true);
    }

    // Search finds what the list would show and nothing else: another person's private topic is
    // not found, and a page of results still fills from below the ones passed over.
    [Fact]
    public async Task SearchTopicsAsync_PassesOverAnotherPersonsPrivateTopics_AndStillFillsThePage()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 4, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        TopicMetadata[] oldestFirst =
        [
            Topic("t-pear-mine", 790, "Pear tart, mine") with { OwnerId = "fran", TenantId = "home" },
            Topic("t-pear-shared", 791, "Pear tart, shared") with { OwnerId = "laura", TenantId = "home", Shared = true },
            Topic("t-pear-laura-1", 792, "Pear tart, Laura's") with { OwnerId = "laura", TenantId = "home" },
            Topic("t-pear-laura-2", 793, "Pear tart, Laura's again") with { OwnerId = "laura", TenantId = "home" }
        ];
        foreach (var topic in oldestFirst)
        {
            await store.SaveTopicAsync(topic with { CreatedAt = clock.GetUtcNow(), LastMessageAt = clock.GetUtcNow() });
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        var first = await store.SearchTopicsAsync(_agentId, "default", _asFran, "pear", null, 1);
        var second = await store.SearchTopicsAsync(_agentId, "default", _asFran, "pear", first.NextCursor, 1);
        var third = await store.SearchTopicsAsync(_agentId, "default", _asFran, "pear", second.NextCursor, 1);

        first.Topics.Select(t => t.TopicId).ShouldBe(["t-pear-shared"]);
        second.Topics.Select(t => t.TopicId).ShouldBe(["t-pear-mine"]);
        third.Topics.ShouldBeEmpty();
    }

    // A search reads the list the person chose: "mine" finds none of another person's private topics
    // even for someone who sees all.
    [Fact]
    public async Task SearchTopicsAsync_Filtered_FindsWhatTheFilterAdmits()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-plum-mine", 795, "Plum jam, mine") with { OwnerId = "fran", TenantId = "home" });
        await store.SaveTopicAsync(Topic("t-plum-laura", 796, "Plum jam, Laura's") with { OwnerId = "laura", TenantId = "home" });

        var seesAll = _asFran with { SeesAll = true };
        var mine = await store.SearchTopicsAsync(_agentId, "default", seesAll, "plum", null, 10, filter: TopicFilter.Mine);
        var everyone = await store.SearchTopicsAsync(_agentId, "default", seesAll, "plum", null, 10);

        mine.Topics.Select(t => t.TopicId).ShouldBe(["t-plum-mine"]);
        everyone.Topics.Select(t => t.TopicId).ShouldBe(["t-plum-mine", "t-plum-laura"], ignoreOrder: true);
    }

    [Fact]
    public async Task SearchTopicsAsync_AnotherSpacesConversation_IsNotFound()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-here", 730, "Marmalade recipe") with { SpaceSlug = "kitchen" });

        var found = await store.SearchTopicsAsync(_agentId, "default", _anyone, "marmalade", null, 10);

        found.Topics.ShouldBeEmpty();
    }

    // The default space's search finds a removed space's topics as its list shows them.
    [Fact]
    public async Task SearchTopicsAsync_AlsoSearchingAnotherSpace_FindsItsConversations()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-attic", 731, "Quince jelly") with { SpaceSlug = "attic" });
        await store.SaveTopicAsync(Topic("t-main", 732, "Quince paste"));

        var found = await store.SearchTopicsAsync(_agentId, "default", _anyone, "quince", null, 10, alsoSpaces: ["attic"]);

        found.Topics.Select(t => t.TopicId).ShouldBe(["t-attic", "t-main"], ignoreOrder: true);
    }

    // A conversation found by something said in it rather than by what it is called.
    [Fact]
    public async Task SearchTopicsAsync_MatchesWhatWasSaidInTheConversation()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-said", 740, "Scheduled task"));
        await store.AppendMessagesAsync(HistoryKey(740),
        [
            new ChatMessage(ChatRole.User, "remind me about the dentist on Thursday"),
            new ChatMessage(ChatRole.Assistant, "noted")
        ]);

        var found = await store.SearchTopicsAsync(_agentId, "default", _anyone, "dentist", null, 10);

        found.Topics.Select(t => t.TopicId).ShouldBe(["t-said"]);
    }

    // A rename must not keep a conversation findable past the history it describes: the document
    // ages on the conversation's own writes alone.
    [Fact]
    public async Task SetTopicNameAsync_DoesNotExtendTheSearchDocumentsLife()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-keepdoc", 780, "Quince jelly"));
        var db = redis.Connection.GetDatabase();
        var docKey = $"topicdoc@home:{_agentId}:780:t-keepdoc";
        await db.KeyExpireAsync(docKey, TimeSpan.FromDays(10));

        await store.SetTopicNameAsync("home", _agentId, 780, "t-keepdoc", "Quince jelly renamed");

        // Redis keeps an expiry as an instant on its own clock, which a container's clock correction
        // can move by a second either way; what a refresh would have set is the archive horizon, months
        // away, so a day's margin tells the two apart without reading the clock to the second.
        var ttl = await db.KeyTimeToLiveAsync(docKey);
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeLessThan(TimeSpan.FromDays(11));
    }

    // A rename and a reply cross: each writes the document once its own change is kept, in either order, from the
    // topic as it was at that change.
    [Fact]
    public async Task WriteAsync_OfATopicAsItWas_TakesBackNeitherItsNameNorItsLastWrite()
    {
        var store = NewStore();
        var asItWas = Topic("t-crossed", 785, "Medlar jam");
        await store.SaveTopicAsync(asItWas);
        await store.SetTopicNameAsync("home", _agentId, 785, "t-crossed", "Medlar jam, «tested»");
        await store.AppendMessagesAsync(HistoryKey(785), [new ChatMessage(ChatRole.Assistant, "set overnight")]);
        var db = redis.Connection.GetDatabase();
        var docKey = $"topicdoc@home:{_agentId}:785:t-crossed";
        var lastWrite = await db.HashGetAsync(docKey, "score");

        await new TopicSearchDocuments(redis.Connection, TimeSpan.FromDays(30)).WriteAsync(asItWas, "said late");

        (await db.HashGetAsync(docKey, "name")).ToString().ShouldBe("Medlar jam, «tested»");
        (await db.HashGetAsync(docKey, "score")).ShouldBe(lastWrite);
        (await db.HashGetAsync(docKey, "text")).ToString().ShouldContain("said late");
    }

    // Nor does what was still being written of a conversation outlive its deletion.
    [Fact]
    public async Task WriteAsync_OfATopicDeletedMeanwhile_WritesNothing()
    {
        var store = NewStore();
        var asItWas = Topic("t-late", 786, "Sorrel soup");
        await store.SaveTopicAsync(asItWas);
        await store.DeleteTopicAsync("home", _agentId, 786, "t-late");

        await new TopicSearchDocuments(redis.Connection, TimeSpan.FromDays(30)).WriteAsync(asItWas, "said late");

        (await redis.Connection.GetDatabase().KeyExistsAsync($"topicdoc@home:{_agentId}:786:t-late")).ShouldBeFalse();
    }

    // Purge takes what a topic is searched by with it, on the same clock and refreshed by the
    // same write, so nothing is left findable after the conversation is gone.
    [Fact]
    public async Task DeleteTopicAsync_TakesWhatItWasSearchedByWithIt()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-gone", 760, "Rhubarb crumble"));

        await store.DeleteTopicAsync("home", _agentId, 760, "t-gone");

        (await store.SearchTopicsAsync(_agentId, "default", _anyone, "rhubarb", null, 10)).Topics.ShouldBeEmpty();
    }

    private static readonly TopicViewer _asFran = new("fran", "home");

    // Every topic these tests write is nobody's unless a test owns it, and a topic nobody owns is its
    // household's.
    private static readonly TopicViewer _anyone = new("anyone", "home");

    private TopicMetadata Topic(string topicId, long chatId, string name, DateTimeOffset? at = null)
    {
        var when = at ?? DateTimeOffset.UtcNow;
        return new TopicMetadata(topicId, chatId, 0, _agentId, name, when, when, TenantId: "home");
    }

    private string HistoryKey(long chatId) =>
        new AgentKey($"{chatId}:0", _agentId).ToString();
}