using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.StateManagers;

[Trait("Category", "Integration")]
public class RedisThreadStateStoreTests(RedisFixture redisFixture) : IClassFixture<RedisFixture>
{
    private RedisThreadStateStore NewStore(
        TimeProvider? time = null,
        int snippetLength = 120,
        TimeSpan? archiveHorizon = null,
        TimeSpan? purgeHorizon = null) =>
        new(redisFixture.Connection,
            new RetentionSettings
            {
                // The shipped horizon unless a test is about purging: it is what the index trim
                // reads, so a short one here would take every seeded topic with it.
                PurgeHorizon = purgeHorizon ?? TimeSpan.FromDays(365),
                SnippetLength = snippetLength,
                ArchiveHorizon = archiveHorizon ?? TimeSpan.FromDays(182)
            },
            time ?? TimeProvider.System);

    [Fact]
    public async Task AppendMessagesAsync_ToFreshKey_StoresMessagesInOrder()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();

        await store.AppendMessagesAsync(key,
        [
            new ChatMessage(ChatRole.User, "hello"),
            new ChatMessage(ChatRole.Assistant, "hi there")
        ]);

        var messages = await store.GetMessagesAsync(key);
        messages.ShouldNotBeNull();
        messages.Select(m => m.Text).ShouldBe(["hello", "hi there"]);
        messages.Select(m => m.Role).ShouldBe([ChatRole.User, ChatRole.Assistant]);
    }

    [Fact]
    public async Task AppendMessagesAsync_AppendsToExistingList_PreservesOrder()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();

        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "first")]);
        await store.AppendMessagesAsync(key,
        [
            new ChatMessage(ChatRole.Assistant, "second"),
            new ChatMessage(ChatRole.User, "third")
        ]);

        var messages = await store.GetMessagesAsync(key);
        messages.ShouldNotBeNull();
        messages.Select(m => m.Text).ShouldBe(["first", "second", "third"]);
    }

    [Fact]
    public async Task SetMessagesAsync_ReplacesExistingHistory()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();

        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "will be replaced")]);
        await store.SetMessagesAsync(key,
        [
            new ChatMessage(ChatRole.User, "replacement a"),
            new ChatMessage(ChatRole.Assistant, "replacement b")
        ]);

        var messages = await store.GetMessagesAsync(key);
        messages.ShouldNotBeNull();
        messages.Select(m => m.Text).ShouldBe(["replacement a", "replacement b"]);
    }

    [Fact]
    public async Task AppendMessagesAsync_SetsExpiration()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();

        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "ttl check")]);

        var ttl = await redisFixture.Connection.GetDatabase().KeyTimeToLiveAsync(key);
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task GetTailMessagesAsync_ListLongerThanMax_ReturnsOnlyTailInOrder()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();
        await store.AppendMessagesAsync(key,
            [.. Enumerable.Range(0, 10).Select(i => new ChatMessage(ChatRole.User, $"m{i}"))]);

        var tail = await store.GetTailMessagesAsync(key, 3);

        tail.ShouldNotBeNull();
        tail.Select(m => m.Text).ShouldBe(["m7", "m8", "m9"]);
    }

    [Fact]
    public async Task GetTailMessagesAsync_MaxLargerThanList_ReturnsAllMessages()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();
        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "only")]);

        var tail = await store.GetTailMessagesAsync(key, 50);

        tail.ShouldNotBeNull();
        tail.ShouldHaveSingleItem().Text.ShouldBe("only");
    }

    [Fact]
    public async Task GetMessageCountAsync_ReturnsListLength_AndZeroForMissingKey()
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var store = NewStore();
        (await store.GetMessageCountAsync(key)).ShouldBe(0);

        await store.AppendMessagesAsync(key,
            [new ChatMessage(ChatRole.User, "a"), new ChatMessage(ChatRole.Assistant, "b")]);

        (await store.GetMessageCountAsync(key)).ShouldBe(2);
    }

    // A space is its household's: two households' topics with the same agent in a space of the same
    // name are two lists, and a topic read by id is found only by its own household.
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

    // A conversation's id is the same whichever household holds it, so it still leads to its topic —
    // which says whose it is — and what is appended to it moves that topic in its own household.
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

    // The default space lists a removed space's topics beside its own (SpaceListing): one page over
    // both orderings by last write, paged across them as one list.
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

    // Every slug the household's topics are kept under, whichever agent's: how the hub finds the
    // spaces a household removed that still hold topics.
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

    [Fact]
    public async Task GetHistoryAsync_ProjectsTheStoredConversation()
    {
        var store = NewStore();
        await store.AppendMessagesAsync(HistoryKey("agent-hist", 900),
        [
            new ChatMessage(ChatRole.User, "hello there"),
            new ChatMessage(ChatRole.Assistant, "hi, how can I help?")
        ]);

        var history = await store.GetHistoryAsync("agent-hist", 900, 0);

        history.Select(h => h.Content).ShouldBe(["hello there", "hi, how can I help?"]);
    }

    // Each message read back carries its entry id, which is what a page names it by to rewrite or fork
    // from; one stored before entry ids is named by its place and what it says.
    [Fact]
    public async Task GetHistoryAsync_NamesEveryMessageByItsEntryId()
    {
        var store = NewStore();
        var stamped = new ChatMessage(ChatRole.User, "hello there");
        stamped.SetEntryId("entry-1");
        var legacy = new ChatMessage(ChatRole.Assistant, "hi, how can I help?");
        var key = HistoryKey("agent-entry", 904);
        await store.AppendMessagesAsync(key, [stamped, legacy]);

        var history = await store.GetHistoryAsync("agent-entry", 904, 0);

        var stored = (await store.GetMessagesAsync(key))!;
        history.Select(h => h.EntryId).ShouldBe(["entry-1", HistoryEntries.IdAt(stored, 1)]);
    }

    // A turn that stopped on a call the person turned down has no text: the rejection is the tool's
    // result and the model says nothing more. Read back as text alone, a reload showed the question
    // with no answer under it, though the live reply had said the call was rejected.
    [Fact]
    public async Task GetHistoryAsync_ATurnEndedByARejectedApproval_ReadsBackAsALineSayingSo()
    {
        var store = NewStore();
        var call = new FunctionCallContent("call-1", "mcp__websearch__web_browse");
        await store.AppendMessagesAsync(HistoryKey("agent-rejected", 903),
        [
            new ChatMessage(ChatRole.User, "log in as me and read the page"),
            new ChatMessage(ChatRole.Assistant, [call]),
            new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent("call-1", ApprovalRejection.ResultFor("mcp__websearch__web_browse"))])
        ]);

        var history = await store.GetHistoryAsync("agent-rejected", 903, 0);

        history.Count.ShouldBe(2);
        var line = history[1];
        line.Role.ShouldBe("assistant");
        line.Content.ShouldBe(ApprovalRejection.Line("mcp__websearch__web_browse"));
        line.Content.ShouldContain("web_browse");
    }

    // The read keeps only text and used to discard a message whose text was empty, which would
    // make an image-only message vanish on reload. The transcript is a record of what was sent.
    [Fact]
    public async Task GetHistoryAsync_AMessageWithAttachmentsAndNoText_SurvivesTheRead()
    {
        var store = NewStore();
        var message = new ChatMessage(ChatRole.User, "");
        message.SetAttachments([
            new AttachmentReference
            {
                Id = "901-0/abc", FileName = "photo.png", MediaType = "image/png", SizeBytes = 4
            }
        ]);

        await store.AppendMessagesAsync(HistoryKey("agent-attach", 901), [message]);

        var read = (await store.GetHistoryAsync("agent-attach", 901, 0)).ShouldHaveSingleItem();
        read.Content.ShouldBeNullOrEmpty();
        read.Attachments!.Single().FileName.ShouldBe("photo.png");
    }

    [Fact]
    public async Task GetHistoryAsync_ProjectsAttachmentsAlongsideTheText()
    {
        var store = NewStore();
        var message = new ChatMessage(ChatRole.User, "what is in this?");
        message.SetAttachments([
            new AttachmentReference
            {
                Id = "902-0/def", FileName = "scan.pdf", MediaType = "application/pdf", SizeBytes = 9
            }
        ]);

        await store.AppendMessagesAsync(HistoryKey("agent-attach-text", 902), [message]);

        var read = (await store.GetHistoryAsync("agent-attach-text", 902, 0)).ShouldHaveSingleItem();
        read.Content.ShouldBe("what is in this?");
        read.Attachments!.Single().MediaType.ShouldBe("application/pdf");
    }

    // A chat-client turn's sender is the name its account goes by, but the client tells its own
    // messages from others' by the account's id, so a person's own message is read back under the
    // account it acted for. A fire's message is nobody's own, whoever's account it runs as, and a
    // message from a channel that knows no account is read back under its sender.
    [Fact]
    public async Task GetHistoryAsync_APersonsOwnMessage_IsReadBackUnderTheAccountItActedFor()
    {
        var store = NewStore();
        var account = new Account("t-1", "u-1");
        var own = Sent("hello", "Fran", new ConversationContext(
            "jack", "903:0", "Fran", new ReplyTarget("signalr", "903:0"),
            Principal: new Principal("signalr", "u-1", account)));
        var fire = Sent("check my orders", "scheduler", new ConversationContext(
            "jack", "903:0", "fran", new ReplyTarget("signalr", "903:0"),
            OriginKind: MessageOriginKind.Schedule, Principal: new Principal("signalr", "u-1", account)));
        var telegram = Sent("hola", "FranTG", new ConversationContext(
            "jack", "903:0", "FranTG", new ReplyTarget("telegram", "903:0")));

        await store.AppendMessagesAsync(HistoryKey("agent-sender", 903), [own, fire, telegram]);

        (await store.GetHistoryAsync("agent-sender", 903, 0)).Select(h => h.SenderId)
            .ShouldBe(["u-1", "scheduler", "FranTG"]);
    }

    // The account says whose message it is; the name it went under is how somebody else reading a
    // shared topic is told who that was.
    [Fact]
    public async Task GetHistoryAsync_APersonsMessage_CarriesTheNameItWasSentUnder()
    {
        var store = NewStore();
        var own = Sent("hello", "Fran", new ConversationContext(
            "jack", "904:0", "Fran", new ReplyTarget("signalr", "904:0"),
            Principal: new Principal("signalr", "u-1", new Account("t-1", "u-1"))));

        await store.AppendMessagesAsync(HistoryKey("agent-sender-name", 904), [own]);

        (await store.GetHistoryAsync("agent-sender-name", 904, 0)).Single().SenderName.ShouldBe("Fran");
    }

    private static ChatMessage Sent(string text, string sender, ConversationContext context)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.SetSenderId(sender);
        message.SetConversationContext(context);
        return message;
    }

    // A topic driven by voice or by a schedule has no browser writing its last-message time, so
    // before this it sorted and aged by when it was created however much was said in it.
    [Fact]
    public async Task AppendMessagesAsync_StampsTheTopicsLastWriteTime()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await store.SaveTopicAsync(new TopicMetadata(
            "t-stamp", 500, 7, "agent-stamp", "Kitchen", clock.GetUtcNow(), LastMessageAt: null, TenantId: "home"));

        clock.Advance(TimeSpan.FromHours(3));
        await store.AppendMessagesAsync(
            HistoryKey("agent-stamp", 500, 7), [new ChatMessage(ChatRole.User, "put the kettle on")]);

        var topic = ((await store.GetTopicPageAsync("agent-stamp", "default", _anyone, null, 10)).Topics).ShouldHaveSingleItem();
        topic.LastMessageAt.ShouldBe(clock.GetUtcNow());
    }

    [Fact]
    public async Task ATopicWrittenToWithNoBrowserAttached_OrdersAheadOfANewerOne()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await store.SaveTopicAsync(new TopicMetadata(
            "t-old", 510, 0, "agent-order", "Older", clock.GetUtcNow(), LastMessageAt: null, TenantId: "home"));

        clock.Advance(TimeSpan.FromHours(1));
        await store.SaveTopicAsync(new TopicMetadata(
            "t-new", 511, 0, "agent-order", "Newer", clock.GetUtcNow(), LastMessageAt: null, TenantId: "home"));

        clock.Advance(TimeSpan.FromHours(1));
        await store.AppendMessagesAsync(
            HistoryKey("agent-order", 510), [new ChatMessage(ChatRole.User, "still talking")]);

        var topics = (await store.GetTopicPageAsync("agent-order", "default", _anyone, null, 10)).Topics;
        topics.Select(t => t.TopicId).ShouldBe(["t-old", "t-new"]);
    }

    // The index is the list. A topic record sitting in the store that nothing put in the index
    // does not exist to anyone looking, which is what makes the scan removable rather than a
    // fallback nobody can prove is dead.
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

    // Written on the same path that stamps the last-write time, so a row can be drawn without
    // reading a single message.
    [Fact]
    public async Task AppendMessagesAsync_StoresASnippetOfWhatWasLastSaid()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 3, 9, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, snippetLength: 12);
        await store.SaveTopicAsync(new TopicMetadata(
            "t-snip", 560, 0, "agent-snippet", "Kitchen", clock.GetUtcNow(), null, TenantId: "home"));

        await store.AppendMessagesAsync(HistoryKey("agent-snippet", 560),
        [
            new ChatMessage(ChatRole.User, "what is the weather"),
            new ChatMessage(ChatRole.Assistant, "cold and bright all afternoon")
        ]);

        var topic = (await store.GetTopicPageAsync("agent-snippet", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.LastMessageSnippet.ShouldBe("cold and bri…");
    }

    // The preview is text: the reply's markdown is read before it is cut.
    [Fact]
    public async Task AppendMessagesAsync_StoresTheSnippetAsText_NotTheRepliesMarkdown()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 3, 9, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, snippetLength: 20);
        await store.SaveTopicAsync(new TopicMetadata(
            "t-snip-md", 561, 0, "agent-snippet-md", "Kitchen", clock.GetUtcNow(), null, TenantId: "home"));

        await store.AppendMessagesAsync(HistoryKey("agent-snippet-md", 561),
            [new ChatMessage(ChatRole.Assistant, "1. **Receta** (`/vault/receta.md`)")]);

        var topic = (await store.GetTopicPageAsync("agent-snippet-md", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.LastMessageSnippet.ShouldBe("1. Receta (/vault/re…");
    }

    // A turn that failed is kept as the person's message and what they were told, the second drawn
    // as the error it was.
    [Fact]
    public async Task GetHistoryAsync_AFailedTurnsAnswer_IsShownAsAnError()
    {
        var store = NewStore();
        var asked = new ChatMessage(ChatRole.User, "Hola");
        var told = new ChatMessage(ChatRole.Assistant, "OpenRouter refused your household's key.");
        asked.MarkFailedTurn();
        told.MarkFailedTurn();
        await store.AppendMessagesAsync(HistoryKey("agent-failed", 590), [asked, told]);

        var history = await store.GetHistoryAsync("agent-failed", 590, 0);

        history.Select(h => (h.Content, h.IsError)).ShouldBe(
            [("Hola", false), ("OpenRouter refused your household's key.", true)]);
    }

    // A request an app composed asks for a structured answer by name; the transcript says so on the
    // request and on the answer it got, so the chat can draw the one as the app's and read the other.
    [Fact]
    public async Task GetHistoryAsync_NamesTheResponseFormat_OnTheRequestThatAskedAndTheAnswer()
    {
        var store = NewStore();
        var asked = new ChatMessage(ChatRole.User, "There is no photo of this meal.");
        asked.SetResponseFormat(new ResponseFormat { Name = "meal_estimate", Schema = System.Text.Json.JsonDocument.Parse("{}").RootElement });
        await store.AppendMessagesAsync(HistoryKey("agent-format", 592),
        [
            new ChatMessage(ChatRole.User, "hola"), new ChatMessage(ChatRole.Assistant, "buenas"),
            asked, new ChatMessage(ChatRole.Assistant, "{\"items\":[]}")
        ]);

        var history = await store.GetHistoryAsync("agent-format", 592, 0);

        history.Select(h => h.ResponseFormat).ShouldBe([null, null, "meal_estimate", "meal_estimate"]);
    }

    // A retry replaces the failed turn: its messages come off the conversation and off the count a
    // badge reads, and a read position past what is left is brought back to it.
    [Fact]
    public async Task DropTailAsync_TakesTheLastMessagesOffTheConversationAndItsCount()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-drop", 591, 0, "agent-drop", "Dropping", DateTimeOffset.UtcNow, null, TenantId: "home"));
        var key = HistoryKey("agent-drop", 591);
        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.Assistant, "two")]);
        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "Hola"), new ChatMessage(ChatRole.Assistant, "refused")]);
        await store.MarkTopicReadAsync("home", "agent-drop", 591, "t-drop", _anyone.UserId);

        await store.DropTailAsync(key, 2);

        (await store.GetMessagesAsync(key))!.Select(m => m.Text).ShouldBe(["one", "two"]);
        var topic = (await store.GetTopicPageAsync("agent-drop", "default", _anyone, null, 10)).Topics.ShouldHaveSingleItem();
        topic.MessageCount.ShouldBe(2);
        topic.ReadPosition.ShouldBe(2);
    }

    // An answer in JSON (a structured format's) previews as its words, never its braces.
    [Fact]
    public async Task AppendMessagesAsync_AJsonAnswersSnippet_IsItsWords()
    {
        var store = NewStore(snippetLength: 60);
        await store.SaveTopicAsync(new TopicMetadata(
            "t-snip-json", 562, 0, "agent-snippet-json", "Meal", DateTimeOffset.UtcNow, null, TenantId: "home"));

        await store.AppendMessagesAsync(HistoryKey("agent-snippet-json", 562),
            [new ChatMessage(ChatRole.Assistant, """{"items":[{"name":"cooked macaroni","portion":"about 200 g","grams":200}],"notes":["Sauce may add sugar."]}""")]);

        var topic = (await store.GetTopicPageAsync("agent-snippet-json", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.LastMessageSnippet.ShouldBe("cooked macaroni · about 200 g · Sauce may add sugar.");
    }

    // Unread is a subtraction of two numbers carried on the topic, so a badge reads no messages.
    [Fact]
    public async Task AppendMessagesAsync_CountsWhatTheTopicHolds()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-count", 580, 0, "agent-count", "Counting", DateTimeOffset.UtcNow, null, TenantId: "home"));

        await store.AppendMessagesAsync(HistoryKey("agent-count", 580),
            [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.Assistant, "two")]);

        var topic = (await store.GetTopicPageAsync("agent-count", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.MessageCount.ShouldBe(2);
        topic.ReadPosition.ShouldBe(0);
    }

    // A badge means what a person would count on screen. The stored list also holds tool and
    // system turns — and a tool-using turn's assistant-role function calls, which the transcript
    // hides — so counting by role alone would badge what the reader is never shown.
    [Fact]
    public async Task AppendMessagesAsync_CountsOnlyTheMessagesAReaderIsShown()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-tools", 585, 0, "agent-tools", "Tooling", DateTimeOffset.UtcNow, null, TenantId: "home"));

        await store.AppendMessagesAsync(HistoryKey("agent-tools", 585),
        [
            new ChatMessage(ChatRole.User, "what is on tonight"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "lookup")]),
            new ChatMessage(ChatRole.Tool, "looked it up"),
            new ChatMessage(ChatRole.System, "a note to itself"),
            new ChatMessage(ChatRole.Assistant, "two things")
        ]);

        var topic = (await store.GetTopicPageAsync("agent-tools", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.MessageCount.ShouldBe(2);
    }

    // An index member whose record is gone is one fewer row, not the end of the range. Deciding
    // the cursor on rows rather than members would stop the list short of everything below it.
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

    // A WebChat conversation's chat id is a 63-bit hash, wider than the double Lua numbers are.
    // The reply stamp patches the record inside Redis, and a stamp that round-trips the id
    // through a double writes noise back over it — after which every read of the topic throws:
    // the sidebar's page, the search hit and the delete all fail on the one poisoned record.
    [Fact]
    public async Task StampingAReply_KeepsAChatIdWiderThanADoubleIntact()
    {
        var store = NewStore();
        const long wideChatId = 6_437_294_812_345_678_901;
        await store.SaveTopicAsync(new TopicMetadata(
            "t-wide-stamp", wideChatId, 0, "agent-wide", "Wide id", DateTimeOffset.UtcNow, null, TenantId: "home"));

        await store.AppendMessagesAsync(
            HistoryKey("agent-wide", wideChatId), [new ChatMessage(ChatRole.Assistant, "a reply")]);

        var topic = (await store.GetTopicPageAsync("agent-wide", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.ChatId.ShouldBe(wideChatId);
        topic.MessageCount.ShouldBe(1);
    }

    // Mark-read is the other in-Redis patch of the same record, so it must carry the id across
    // its round trip the same way.
    [Fact]
    public async Task MarkTopicReadAsync_KeepsAChatIdWiderThanADoubleIntact()
    {
        var store = NewStore();
        const long wideChatId = 8_935_141_660_703_064_219;
        await store.SaveTopicAsync(new TopicMetadata(
            "t-wide-read", wideChatId, 0, "agent-wide-read", "Wide id", DateTimeOffset.UtcNow, null,
            MessageCount: 2, TenantId: "home"));

        await store.MarkTopicReadAsync("home", "agent-wide-read", wideChatId, "t-wide-read", _anyone.UserId);

        var topic = (await store.GetTopicPageAsync("agent-wide-read", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.ChatId.ShouldBe(wideChatId);
        topic.ReadPosition.ShouldBe(2);
    }

    // The read position is set from what the store knows rather than from what a browser
    // believed a moment ago, so a reply that landed between the two is not counted unread.
    [Fact]
    public async Task MarkTopicReadAsync_MovesTheReadPositionToTheMessageCount()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-read", 590, 0, "agent-read", "Reading", DateTimeOffset.UtcNow, null, TenantId: "home"));
        await store.AppendMessagesAsync(HistoryKey("agent-read", 590),
            [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.Assistant, "two")]);

        await store.MarkTopicReadAsync("home", "agent-read", 590, "t-read", _anyone.UserId);

        var topic = (await store.GetTopicPageAsync("agent-read", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.ReadPosition.ShouldBe(topic.MessageCount);
    }

    // How far a topic was read is each person's own: in a shared topic Carlos wrote and read the
    // reply, and Ana — who had not — was shown nothing unread, the topic holding one position for all.
    // A topic read before positions were a person's keeps that one for whoever has none of their own.
    [Fact]
    public async Task MarkTopicReadAsync_IsThePersonsOwn_AndAPositionFromBeforeStandsForEveryoneElse()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-read-own", 592, 0, "agent-read-own", "Shared", DateTimeOffset.UtcNow, null,
            ReadPosition: 1, TenantId: "home"));
        await store.AppendMessagesAsync(HistoryKey("agent-read-own", 592),
            [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.Assistant, "two"), new ChatMessage(ChatRole.User, "three")]);

        await store.MarkTopicReadAsync("home", "agent-read-own", 592, "t-read-own", "carlos");

        var carlos = (await store.GetTopicPageAsync("agent-read-own", "default", new TopicViewer("carlos", "home"), null, 10))
            .Topics.ShouldHaveSingleItem();
        carlos.ReadPosition.ShouldBe(3);
        var ana = (await store.GetTopicPageAsync("agent-read-own", "default", new TopicViewer("ana", "home"), null, 10))
            .Topics.ShouldHaveSingleItem();
        ana.ReadPosition.ShouldBe(1, "Carlos's reading is not Ana's");

        await store.DropTailAsync(HistoryKey("agent-read-own", 592), 2);
        (await store.GetTopicPageAsync("agent-read-own", "default", new TopicViewer("carlos", "home"), null, 10))
            .Topics.ShouldHaveSingleItem().ReadPosition.ShouldBe(1, "a position past what is left is what is left");
    }

    // Stamp runs on the Agent host and mark-read on the channel host, against the same record.
    // Whole-record read-modify-write loses one side's fields on the designed flow — mark-read
    // fires while the reply is being stamped — so each writer must patch only its own fields
    // atomically.
    [Fact]
    public async Task MarkTopicReadAsync_RacingTheStampOfAReply_LosesNeitherWrite()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-race", 650, 0, "agent-race", "Racing", DateTimeOffset.UtcNow, null, TenantId: "home"));

        // Interleaved in batches rather than as one burst of two hundred. What is under test is that
        // an append and a read-stamp racing each other lose neither write, and a batch of ten of
        // each races them just as thoroughly. Issuing all two hundred at once raced the multiplexer
        // instead: the whole suite shares this connection, and a backlog deep enough to trip its
        // internal failure aborted the test with a connection error rather than a lost write.
        foreach (var batch in Enumerable.Range(0, 100).Chunk(10))
        {
            await Task.WhenAll(batch.SelectMany(i => new[]
            {
                store.AppendMessagesAsync(
                    HistoryKey("agent-race", 650), [new ChatMessage(ChatRole.Assistant, $"reply {i}")]),
                store.MarkTopicReadAsync("home", "agent-race", 650, "t-race", _anyone.UserId)
            }));
        }

        await store.MarkTopicReadAsync("home", "agent-race", 650, "t-race", _anyone.UserId);

        var topic = (await store.GetTopicPageAsync("agent-race", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem();
        topic.MessageCount.ShouldBe(100);
        topic.ReadPosition.ShouldBe(100);
    }

    // Keyset paging over the structure that already defines the order, so reaching page five
    // costs what page one costs.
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

    // A page is a page of what the viewer may know exists: another person's private topics are
    // passed over and the page fills from below them, so a list is never cut short — or ended — by
    // rows the viewer will never be shown.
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

    // "Sees all conversations" is the household's every topic, and still only the household's.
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

    // Someone who sees all reads their own list by default: a page of "mine" passes over every other
    // person's private topic and still fills, and one person's page holds theirs alone.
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

    // Two conversations written the same millisecond share a score. A cursor of the score alone
    // with an exclusive stop would lose whichever tied row a page break split off — permanently,
    // because paging only ever fetches backwards.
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

    // Archived by age is where a topic sits in the index and never a state it carries: the cutoff is
    // subtracted from the current time when the range is built, so the boundary moves with the
    // clock and nothing is written on either side of it.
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

    // Age archives and a write brings back, with nothing told to either: the write that moved its
    // score is the whole of it.
    [Fact]
    public async Task AppendMessagesAsync_ToAnArchivedTopic_ReturnsItToTheOrdinaryList()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 2, 0, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock, archiveHorizon: TimeSpan.FromDays(30));
        await store.SaveTopicAsync(Topic("t-back", 620, "agent-unarchive", clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromDays(31));
        (await store.GetTopicPageAsync("agent-unarchive", "default", _anyone, null, 10)).Topics.ShouldBeEmpty();

        await store.AppendMessagesAsync(
            HistoryKey("agent-unarchive", 620), [new ChatMessage(ChatRole.User, "back again")]);

        (await store.GetTopicPageAsync("agent-unarchive", "default", _anyone, null, 10))
            .Topics.Select(t => t.TopicId).ShouldBe(["t-back"]);
        (await store.GetTopicPageAsync("agent-unarchive", "default", _anyone, null, 10, archived: true))
            .Topics.ShouldBeEmpty();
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

    // Archived by hand, a topic keeps its last write: its place among the archived rows is by it, and
    // nothing about when it is purged moves.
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

    // The same promise age makes: whoever writes in an archived topic, it is current again.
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

    // A rename, a share, a read and a rewrite are not writing in it. A WebChat chat id is a 63-bit
    // hash, which the scripts must not round.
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
        await store.SaveTopicAsync(archived with { Name = "Renamed" }, keepTtl: true);
        await store.MarkTopicReadAsync("home", agent, chatId, "t-kept", _anyone.UserId);
        var entryId = (await store.GetHistoryAsync(agent, chatId, 0))[0].EntryId!;
        (await store.RewriteAsync(HistoryKey(agent, chatId), new CutFrom(entryId, entryId))).ShouldBeOfType<Rewritten>();

        (await ListedAsync(store, agent)).ShouldBeEmpty();
        (await ListedAsync(store, agent, archived: true)).ShouldBe(["t-kept"]);
    }

    // One list by last write, whichever way each topic came to be archived, so a page of it ends where
    // the next begins even when a topic archived by hand is newer than the horizon.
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

    // Past the horizon age alone keeps it archived, so taking the mark off would bring nothing back:
    // the row is not told it was archived by hand, and offers no way back but writing in it.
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

    // A removed space whose every topic was archived still holds them.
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

    // Expiry drops a topic's record but leaves its index member behind, and those members sit
    // below the archive horizon where nothing reads — so nothing would ever notice them. Score is
    // last write, so everything below the purge cutoff is expired by definition and one range
    // removal takes the lot without scanning anything.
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

    // Reading a conversation is not writing to it. A mark-read that reset the TTL would keep the
    // record and its search document alive months past the history they describe, and search
    // would return a conversation with an empty transcript.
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
    public async Task SaveTopicAsync_KeepingTheTtl_DoesNotExtendTheTopicsLife()
    {
        var store = NewStore();
        await store.SaveTopicAsync(Topic("t-rename", 681, "agent-keep", DateTimeOffset.UtcNow));
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync("topic@home:agent-keep:681:t-rename", TimeSpan.FromDays(10));

        var renamed = (await store.GetTopicAsync("home", "agent-keep", 681, "t-rename"))! with { Name = "Renamed" };
        await store.SaveTopicAsync(renamed, keepTtl: true);

        var ttl = await db.KeyTimeToLiveAsync("topic@home:agent-keep:681:t-rename");
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(10));
        (await store.GetTopicAsync("home", "agent-keep", 681, "t-rename"))!.Name.ShouldBe("Renamed");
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

    private static async Task<IEnumerable<string>> ListedAsync(
        RedisThreadStateStore store, string agentId, bool archived = false) =>
        (await store.GetTopicPageAsync(agentId, "default", _anyone, null, 10, archived)).Topics.Select(t => t.TopicId);

    private static TopicMetadata Topic(string topicId, long chatId, string agentId, DateTimeOffset at) =>
        new(topicId, chatId, 0, agentId, topicId, at, at, TenantId: "home");

    private static readonly Account _fran = new("home", "fran");
    private static readonly Account _laura = new("home", "laura");
    private static readonly TopicViewer _asFran = new(_fran.UserId, _fran.TenantId);

    // Every topic these tests write is nobody's unless a test owns it, and a topic nobody owns is its
    // household's, so a viewer of the household who is no one in particular reads them all.
    private static readonly TopicViewer _anyone = new("anyone", "home");

    private static TopicMetadata Owned(
        string topicId, long chatId, string name, Account owner, string agentId = "agent-private") =>
        new(topicId, chatId, 0, agentId, name, DateTimeOffset.UnixEpoch, null,
            OwnerId: owner.UserId, TenantId: owner.TenantId);

    // Chat ids ascend with the index so a bump can be aimed at a known conversation.
    private static async Task SeedTopicsAsync(
        RedisThreadStateStore store, FakeTimeProvider clock, string agentId, int count)
    {
        foreach (var i in Enumerable.Range(0, count))
        {
            await store.SaveTopicAsync(new TopicMetadata(
                $"t-{agentId}-{i}", 600 + i, 0, agentId, $"topic-{i}", clock.GetUtcNow(), clock.GetUtcNow(), TenantId: "home"));
            clock.Advance(TimeSpan.FromMinutes(1));
        }
    }

    // Bypasses SaveTopicAsync on purpose: a topic record that nothing ever put in the index.
    private async Task WriteTopicRecordDirectlyAsync(TopicMetadata topic)
    {
        await redisFixture.Connection.GetDatabase().StringSetAsync(
            $"topic@{topic.TenantId}:{topic.AgentId}:{topic.ChatId}:{topic.TopicId}",
            System.Text.Json.JsonSerializer.Serialize(topic));
    }

    private static string HistoryKey(string agentId, long chatId, long threadId = 0) =>
        new AgentKey($"{chatId}:{threadId}", agentId).ToString();
}