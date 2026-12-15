using Domain.Agents;
using Domain.DTOs;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Integration.StateManagers;

// A conversation's summary is one of the keys its history owns: against a real Redis because what is
// claimed is which keys a deletion and a clearing take, and that the summary ages as the history does.
public partial class RedisThreadStateStoreTests
{
    [Fact]
    public async Task ASummary_IsReadBackAsItWasKept_AndTheLatestIsTheOneKept()
    {
        var store = NewStore();
        var key = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");

        (await store.FindAsync(key, default)).ShouldBeNull();
        await store.KeepAsync(key, ConversationCompaction.AfterCall("call-1", "first summary"), default);
        await store.KeepAsync(key, ConversationCompaction.OfTurn("entry-9", "second summary,\nof the first and what came since"), default);

        (await store.FindAsync(key, default)).ShouldBe(
            ConversationCompaction.OfTurn("entry-9", "second summary,\nof the first and what came since"));
    }

    [Fact]
    public async Task ASummary_IsItsOwnConversations()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        await store.KeepAsync(new AgentKey($"9100:{thread}", "agent-compacted"), ConversationCompaction.AfterCall("call-1", "summary"), default);

        (await store.FindAsync(new AgentKey($"9100:{thread}", "another-agent"), default)).ShouldBeNull();
        (await store.FindAsync(new AgentKey($"9101:{thread}", "agent-compacted"), default)).ShouldBeNull();
    }

    [Fact]
    public async Task ASummary_AgesAsItsHistoryDoes()
    {
        var store = NewStore(purgeHorizon: TimeSpan.FromMinutes(10));
        var key = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");

        await store.KeepAsync(key, ConversationCompaction.AfterCall("call-1", "summary"), default);

        var left = await redisFixture.Connection.GetDatabase().KeyTimeToLiveAsync(RedisThreadStateStore.CompactionKey(key.ToString()));
        left.ShouldNotBeNull();
        left.Value.ShouldBeInRange(TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }

    // A summary of a history that is gone would be read in place of whatever is written there next.
    [Fact]
    public async Task ADeletedConversation_AndAClearedOne_KeepNoSummary()
    {
        var store = NewStore();
        var deleted = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");
        var cleared = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");
        foreach (var key in new[] { deleted, cleared })
        {
            await store.AppendMessagesAsync(key.ToString(), [new ChatMessage(ChatRole.User, "hello")]);
            await store.KeepAsync(key, ConversationCompaction.AfterCall("call-1", "summary"), default);
        }

        await store.DeleteAsync(deleted);
        await store.ClearAsync(cleared);

        (await store.FindAsync(deleted, default)).ShouldBeNull();
        (await store.FindAsync(cleared, default)).ShouldBeNull();
    }
}