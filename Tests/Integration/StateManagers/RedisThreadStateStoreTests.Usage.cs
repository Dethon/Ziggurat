using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Integration.StateManagers;

// What a conversation's requests cost is one of the keys its history owns: against a real Redis because
// what is claimed is that requests counted at once all count, which keys a deletion and a clearing
// take, and that the count ages as the history does.
public partial class RedisThreadStateStoreTests
{
    private const string Counted = "agent-counted";

    [Fact]
    public async Task AConversationNothingWasAskedOf_HasNoUsage()
    {
        var store = NewStore();

        (await store.GetUsageAsync(Counted, 9200, Random.Shared.Next())).ShouldBeNull();
    }

    [Fact]
    public async Task EachRequest_AddsToItsConversationsTotals_AndTheLatestSaysWhatItWeighsNow()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var key = new AgentKey($"9200:{thread}", Counted).ToString();

        await store.CountAsync(key, new RequestUsage(1_000, 200, 0, new ContextSize(1_200, 500_000, 1_000_000)), default);
        await store.CountAsync(key, new RequestUsage(1_500, 300, 1_000, new ContextSize(1_800, 500_000, 1_000_000)), default);

        (await store.GetUsageAsync(Counted, 9200, thread)).ShouldBe(
            new ConversationUsage(2_500, 500, 1_000, 2, 1_800, 500_000, 1_000_000));
    }

    // A worker's request, or the one a summary is asked of, is paid for by the conversation and is no
    // part of what the conversation reads as.
    [Fact]
    public async Task ARequestThatSaysNothingOfTheContext_LeavesItAsTheLastOneSaid()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var key = new AgentKey($"9200:{thread}", Counted).ToString();

        await store.CountAsync(key, new RequestUsage(1_000, 200, 400, new ContextSize(1_200, 500_000, null)), default);
        await store.CountAsync(key, new RequestUsage(70, 30, 10), default);

        (await store.GetUsageAsync(Counted, 9200, thread)).ShouldBe(new ConversationUsage(1_070, 230, 410, 2, 1_200, 500_000));
    }

    // A summary the person asked for leaves the conversation smaller with no request to say so.
    [Fact]
    public async Task AConversationSaidToReadAsLess_KeepsWhatItCost()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var key = new AgentKey($"9200:{thread}", Counted).ToString();
        await store.CountAsync(key, new RequestUsage(9_000, 200, 400, new ContextSize(9_200, 500_000, null)), default);

        await store.ReadsAsAsync(key, new ContextSize(700, 500_000, null), default);

        (await store.GetUsageAsync(Counted, 9200, thread)).ShouldBe(new ConversationUsage(9_000, 200, 400, 1, 700, 500_000));
    }

    // A model changed to one that is summarised nowhere, or whose window nobody knows: the size the
    // last model had is not this one's.
    [Fact]
    public async Task TheContextsLimits_AreTheLatestRequestsAlone()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var key = new AgentKey($"9200:{thread}", Counted).ToString();

        await store.CountAsync(key, new RequestUsage(1_000, 200, null, new ContextSize(1_200, 500_000, 1_000_000)), default);
        await store.CountAsync(key, new RequestUsage(1_000, 200, null, new ContextSize(1_400, null, null)), default);

        (await store.GetUsageAsync(Counted, 9200, thread)).ShouldBe(new ConversationUsage(2_000, 400, null, 2, 1_400));
    }

    // "Nothing was cached" and "the provider said nothing of caching" are told apart, as the metrics do.
    [Fact]
    public async Task CachedTokens_AreUnknownUntilARequestSaysSome()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var key = new AgentKey($"9200:{thread}", Counted).ToString();

        await store.CountAsync(key, new RequestUsage(1_000, 200, null), default);
        (await store.GetUsageAsync(Counted, 9200, thread))!.CachedInputTokens.ShouldBeNull();

        await store.CountAsync(key, new RequestUsage(1_000, 200, 0), default);
        (await store.GetUsageAsync(Counted, 9200, thread))!.CachedInputTokens.ShouldBe(0);
    }

    // A conversation's workers run beside each other, each counting under it.
    [Fact]
    public async Task RequestsCountedAtOnce_AllCount()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        var key = new AgentKey($"9200:{thread}", Counted).ToString();

        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => store.CountAsync(key, new RequestUsage(10, 2, 5), default)));

        (await store.GetUsageAsync(Counted, 9200, thread)).ShouldBe(new ConversationUsage(400, 80, 200, 40));
    }

    [Fact]
    public async Task Usage_IsItsOwnConversations()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        await store.CountAsync(new AgentKey($"9200:{thread}", Counted).ToString(), new RequestUsage(10, 2, 5), default);

        (await store.GetUsageAsync("another-agent", 9200, thread)).ShouldBeNull();
        (await store.GetUsageAsync(Counted, 9201, thread)).ShouldBeNull();
    }

    [Fact]
    public async Task Usage_AgesAsItsHistoryDoes()
    {
        var store = NewStore(purgeHorizon: TimeSpan.FromMinutes(10));
        var key = new AgentKey($"9200:{Random.Shared.Next()}", Counted).ToString();

        await store.CountAsync(key, new RequestUsage(10, 2, 5), default);

        var left = await redisFixture.Connection.GetDatabase().KeyTimeToLiveAsync(RedisThreadStateStore.UsageKey(key));
        left.ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }

    // What a history that is gone weighed would be shown for whatever is written there next.
    [Fact]
    public async Task ADeletedConversation_AndAClearedOne_KeepNoUsage()
    {
        var store = NewStore();
        var deleted = Random.Shared.Next();
        var cleared = Random.Shared.Next();
        foreach (var thread in new[] { deleted, cleared })
        {
            var key = new AgentKey($"9200:{thread}", Counted).ToString();
            await store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "hello")]);
            await store.CountAsync(key, new RequestUsage(10, 2, 5, new ContextSize(12, null, null)), default);
        }

        await store.DeleteAsync(new AgentKey($"9200:{deleted}", Counted));
        await store.ClearAsync(new AgentKey($"9200:{cleared}", Counted));

        (await store.GetUsageAsync(Counted, 9200, deleted)).ShouldBeNull();
        (await store.GetUsageAsync(Counted, 9200, cleared)).ShouldBeNull();
    }
}