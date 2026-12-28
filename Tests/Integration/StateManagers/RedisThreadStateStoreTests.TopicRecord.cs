using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Integration.StateManagers;

public partial class RedisThreadStateStoreTests
{
    // A topic driven by voice or by a schedule has no browser writing its last-message time.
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

    // Written with the last-write stamp, so a row is drawn without reading a message.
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

    // A retry replaces the failed turn; a read position past what is left is brought back to it.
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

        (await store.DropTailAsync(key, 2, lineLength: 4)).ShouldBeTrue();

        (await store.GetMessagesAsync(key))!.Select(m => m.Text).ShouldBe(["one", "two"]);
        var topic = (await store.GetTopicPageAsync("agent-drop", "default", _anyone, null, 10)).Topics.ShouldHaveSingleItem();
        topic.MessageCount.ShouldBe(2);
        topic.ReadPosition.ShouldBe(2);
    }

    // Refused where no agent ran it, by the hub or the agent: unread and shown in the topic list as any turn is, and
    // the retry takes its place.
    [Fact]
    public async Task KeepUnansweredAsync_ARefusedMessage_IsTheTopicsLatest_UntilItsRetryTakesItsPlace()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 3, 9, 0, 0, TimeSpan.Zero));
        var store = NewStore(clock);
        await store.SaveTopicAsync(new TopicMetadata(
            "t-refused", 595, 0, "agent-refused", "Refused", clock.GetUtcNow(), null, TenantId: "home"));
        var key = new AgentKey("595:0", "agent-refused");
        await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.Assistant, "two")]);
        await store.MarkTopicReadAsync("home", "agent-refused", 595, "t-refused", _anyone.UserId);
        clock.Advance(TimeSpan.FromMinutes(1));

        await refuse("Signed out", "c-1");
        await refuse("Not live", "c-2", retryOf: "c-1");

        (await store.GetMessagesAsync(key.ToString()))!.Select(m => m.Text)
            .ShouldBe(["one", "two", "Hola", "Not live"]);
        var topic = (await store.GetTopicPageAsync("agent-refused", "default", _anyone, null, 10)).Topics.ShouldHaveSingleItem();
        topic.MessageCount.ShouldBe(4);
        topic.ReadPosition.ShouldBe(2);
        topic.LastMessageSnippet.ShouldBe("Not live");
        topic.LastMessageAt.ShouldBe(clock.GetUtcNow());

        Task refuse(string why, string sentAs, string? retryOf = null)
        {
            var message = new ChatMessage(ChatRole.User, "Hola");
            message.SetSentAs(sentAs);
            message.SetRetryOf(retryOf);
            return store.KeepUnansweredAsync(key, [message], new TurnEnding.Failed(why), clock.GetUtcNow());
        }
    }

    // Between a retry's last look at the line and its trim a schedule can deliver into the conversation, and
    // the end of the line is then the schedule's.
    [Fact]
    public async Task DropTailAsync_OnALineSomebodyAddedToSince_TakesNothing()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-drop-late", 593, 0, "agent-drop-late", "Dropping", DateTimeOffset.UtcNow, null, TenantId: "home"));
        var key = HistoryKey("agent-drop-late", 593);
        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "Hola"), new ChatMessage(ChatRole.Assistant, "refused")]);
        await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.Assistant, "Time to stretch")]);

        (await store.DropTailAsync(key, 2, lineLength: 2)).ShouldBeFalse();

        (await store.GetMessagesAsync(key))!.Select(m => m.Text).ShouldBe(["Hola", "refused", "Time to stretch"]);
        (await store.GetTopicPageAsync("agent-drop-late", "default", _anyone, null, 10)).Topics
            .ShouldHaveSingleItem().MessageCount.ShouldBe(3);
    }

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

    // The stored list also holds tool and system turns and the hidden assistant-role function calls.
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

    // A WebChat chat id is a 63-bit hash, wider than Lua's doubles: a stamp round-tripping it through one
    // wrote noise back, and every later read of the topic threw.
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

        await store.DropTailAsync(HistoryKey("agent-read-own", 592), 2, lineLength: 3);
        (await store.GetTopicPageAsync("agent-read-own", "default", new TopicViewer("carlos", "home"), null, 10))
            .Topics.ShouldHaveSingleItem().ReadPosition.ShouldBe(1, "a position past what is left is what is left");
    }

    // Stamp (Agent host) and mark-read (channel host) patch the same record, mark-read firing while a reply
    // is stamped: each patches only its own fields, atomically.
    [Fact]
    public async Task MarkTopicReadAsync_RacingTheStampOfAReply_LosesNeitherWrite()
    {
        var store = NewStore();
        await store.SaveTopicAsync(new TopicMetadata(
            "t-race", 650, 0, "agent-race", "Racing", DateTimeOffset.UtcNow, null, TenantId: "home"));

        // In batches of ten: two hundred at once raced the shared multiplexer instead, and its backlog
        // failure aborted the test with a connection error.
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
}