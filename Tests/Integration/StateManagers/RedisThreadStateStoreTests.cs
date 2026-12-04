using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.StateManagers;

//   RedisThreadStateStoreTests.cs              the message list, and the shared helpers
//   RedisThreadStateStoreTests.Listing.cs      the topic index: households, spaces, viewers, paging
//   RedisThreadStateStoreTests.History.cs      reading a conversation back for the page
//   RedisThreadStateStoreTests.TopicRecord.cs  last write, snippet, counts and read positions on the record
//   RedisThreadStateStoreTests.Lifetime.cs     archived by age and by hand, purge and expiry
[Trait("Category", "Integration")]
public partial class RedisThreadStateStoreTests(RedisFixture redisFixture) : IClassFixture<RedisFixture>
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