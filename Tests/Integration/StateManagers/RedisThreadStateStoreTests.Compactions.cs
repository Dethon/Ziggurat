using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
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

        (await store.FindAsync(key.ToString(), default)).ShouldBeNull();
        await store.KeepAsync(key.ToString(), ConversationCompaction.AfterCall("call-1", "first summary"), default);
        await store.KeepAsync(key.ToString(), ConversationCompaction.OfTurn("entry-9", "second summary,\nof the first and what came since"), default);

        (await store.FindAsync(key.ToString(), default)).ShouldBe(
            ConversationCompaction.OfTurn("entry-9", "second summary,\nof the first and what came since"));
    }

    // A reader of the conversation is shown where it was summarised while a turn was at work, on the
    // call each summary's round ended with, as the turn's page was while it streamed.
    [Fact]
    public async Task GetHistoryAsync_ACallTheConversationWasSummarisedAfter_SaysSo()
    {
        var store = NewStore();
        var chatId = 9100L + Random.Shared.Next(1, 1_000_000);
        var key = new AgentKey($"{chatId}:0", "agent-compacted");
        await store.AppendMessagesAsync(key.ToString(),
        [
            new ChatMessage(ChatRole.User, "make it good"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "look", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "thin")]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "look", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", "thicker")]),
            new ChatMessage(ChatRole.Assistant, "Done.")
        ]);
        await store.KeepAsync(
            key.ToString(),
            ConversationCompaction.AfterCall("c1", "one look done") with
            {
                Marks = new Dictionary<string, CompactionMark> { ["c1"] = new(212_000, 31_000) }
            },
            default);

        var history = await store.GetHistoryAsync("agent-compacted", chatId, 0);

        history[^1].Steps.ShouldNotBeNull().Select(s => s.Tool!.Compacted)
            .ShouldBe([new CompactionMark(212_000, 31_000), null]);
    }

    [Fact]
    public async Task ASummary_IsItsOwnConversations()
    {
        var store = NewStore();
        var thread = Random.Shared.Next();
        await store.KeepAsync(new AgentKey($"9100:{thread}", "agent-compacted").ToString(), ConversationCompaction.AfterCall("call-1", "summary"), default);

        (await store.FindAsync(new AgentKey($"9100:{thread}", "another-agent").ToString(), default)).ShouldBeNull();
        (await store.FindAsync(new AgentKey($"9101:{thread}", "agent-compacted").ToString(), default)).ShouldBeNull();
    }

    [Fact]
    public async Task ASummary_AgesAsItsHistoryDoes()
    {
        var store = NewStore(purgeHorizon: TimeSpan.FromMinutes(10));
        var key = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");

        await store.KeepAsync(key.ToString(), ConversationCompaction.AfterCall("call-1", "summary"), default);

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
            await store.KeepAsync(key.ToString(), ConversationCompaction.AfterCall("call-1", "summary"), default);
        }

        await store.DeleteAsync(deleted);
        await store.ClearAsync(cleared);

        (await store.FindAsync(deleted.ToString(), default)).ShouldBeNull();
        (await store.FindAsync(cleared.ToString(), default)).ShouldBeNull();
    }

    // A worker's run is its conversation's, and so is the summary the run is read through.
    [Fact]
    public async Task ADeletedConversation_AndAClearedOne_KeepNoSummaryOfTheirRuns()
    {
        var store = NewStore();
        var deleted = new WorkerRunKey(new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted"), "0a1b2c3d");
        var cleared = new WorkerRunKey(new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted"), "0a1b2c3d");
        foreach (var run in new[] { deleted, cleared })
        {
            await store.AppendMessagesAsync(run.Parent.ToString(), [new ChatMessage(ChatRole.User, "hello")]);
            await store.AppendMessagesAsync(run.ToString(), [new ChatMessage(ChatRole.User, "find it")]);
            await store.KeepAsync(run.ToString(), ConversationCompaction.AfterCall("call-1", "summary"), default);
        }

        await store.DeleteAsync(deleted.Parent);
        await store.ClearAsync(cleared.Parent);

        (await store.FindAsync(deleted.ToString(), default)).ShouldBeNull();
        (await store.FindAsync(cleared.ToString(), default)).ShouldBeNull();
    }

    // A fork's copy of a run is that run whole, so what it was summarised to still stands for it: the
    // fork's agent carries the run on from the summary rather than paying for it again.
    [Fact]
    public async Task AForksRun_IsReadThroughTheSummaryItsSourceWas()
    {
        var store = NewStore(purgeHorizon: TimeSpan.FromMinutes(10));
        var source = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");
        var fork = new AgentKey($"9100:{Random.Shared.Next()}", "agent-compacted");
        var summarised = new WorkerRunKey(source, "0a1b2c3d");
        var whole = new WorkerRunKey(source, "4e5f6a7b");
        foreach (var run in new[] { summarised, whole })
        {
            await store.AppendMessagesAsync(run.ToString(), [new ChatMessage(ChatRole.User, "find it")]);
        }

        await store.KeepAsync(summarised.ToString(), ConversationCompaction.AfterCall("call-1", "summary"), default);

        await store.CopyRunsAsync(source, fork);

        var copy = new WorkerRunKey(fork, "0a1b2c3d").ToString();
        (await store.FindAsync(copy, default)).ShouldBe(ConversationCompaction.AfterCall("call-1", "summary"));
        (await store.FindAsync(new WorkerRunKey(fork, "4e5f6a7b").ToString(), default)).ShouldBeNull();
        var left = await redisFixture.Connection.GetDatabase().KeyTimeToLiveAsync(RedisThreadStateStore.CompactionKey(copy));
        left.ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }
}