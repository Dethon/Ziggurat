using System.Text.Json;
using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Integration.StateManagers;

// A worker's runs are kept under the conversation that ran them (WorkerRunKey), and are that
// conversation's: drawn inside its calls, kept as long as it is, gone when it goes, copied when it forks.
public partial class RedisThreadStateStoreTests
{
    private static AgentKey Conversation(string agentId, out long chatId)
    {
        chatId = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        return new AgentKey($"{chatId}:0", agentId);
    }

    private static ChatMessage[] ARun(string callId)
    {
        var task = new ChatMessage(ChatRole.User, "find the red file");
        task.SetWorkerCallId(callId);
        return
        [
            task,
            new ChatMessage(ChatRole.Assistant,
                [new TextReasoningContent("looking around"), new FunctionCallContent("w1", "glob", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("w1", "a.txt")]),
            new ChatMessage(ChatRole.Assistant, "It is a.txt")
        ];
    }

    private static ChatMessage[] ATurnThatRan(string callId) =>
    [
        new(ChatRole.User, "which file is red?"),
        new(ChatRole.Assistant, [new FunctionCallContent(callId, "domain__subagents__run_subagent", new Dictionary<string, object?>())]),
        new(ChatRole.Tool, [new FunctionResultContent(callId, """{"status":"completed","result":"It is a.txt","runId":"0a1b2c3d"}""")]),
        new(ChatRole.Assistant, "a.txt")
    ];

    [Fact]
    public async Task GetHistoryAsync_ACallThatRanAWorker_IsDrawnWithWhatTheWorkerDid()
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out var chatId);
        await store.AppendMessagesAsync(parent.ToString(), ATurnThatRan("call-1"));
        await store.AppendMessagesAsync(new WorkerRunKey(parent, "0a1b2c3d").ToString(), ARun("call-1"));

        var history = await store.GetHistoryAsync("agent-runs", chatId, 0);

        var call = history[^1].Steps.ShouldNotBeNull().ShouldHaveSingleItem().Tool.ShouldNotBeNull();
        var steps = call.Steps.ShouldNotBeNull();
        steps.Select(s => s.At).ShouldBe([0, 1]);
        steps[0].Reasoning.ShouldBe("looking around");
        steps[1].Tool.ShouldNotBeNull().Result.ShouldBe("a.txt");
    }

    // A conversation is opened on its outline, where a reply says only what its folded group shows, and the
    // detail of one is read as its group is opened: the same steps the whole history has, worker and all.
    [Fact]
    public async Task AnOutline_LeavesTheDetailOut_AndTheStepsOfTheRepliesAskedFor_AreTheHistorysOwn()
    {
        var store = NewStore();
        var parent = Conversation("agent-outline", out var chatId);
        await store.AppendMessagesAsync(parent.ToString(), [.. ATurnThatRan("call-1"), .. ATurnThatRan("call-2")]);
        await store.AppendMessagesAsync(new WorkerRunKey(parent, "0a1b2c3d").ToString(), ARun("call-1"));

        var whole = await store.GetHistoryAsync("agent-outline", chatId, 0);
        var outline = await store.GetHistoryOutlineAsync("agent-outline", chatId, 0);
        var steps = await store.GetStepsAsync("agent-outline", chatId, 0, [whole[1].EntryId!, "nobody's"]);

        whole.ShouldAllBe(m => !m.StepsOutlined);
        outline.Select(m => m.StepsOutlined).ShouldBe([false, true, false, true]);
        outline.Select(m => m with { Steps = null, StepsOutlined = false }).ShouldBe(whole.Select(m => m with { Steps = null }), new AsJson());
        outline.SelectMany(m => m.Steps ?? []).Select(s => s.Tool!).ShouldAllBe(
            t => t.Name != null && t.Outcome == ToolCallOutcome.Done && t.Arguments == null && t.Result == null && t.Steps == null);
        var read = steps.ShouldHaveSingleItem();
        read.EntryId.ShouldBe(whole[1].EntryId);
        read.Steps.ShouldNotBeNull().ShouldBe(whole[1].Steps!, new AsJson());
        read.Steps![0].Tool!.Steps.ShouldNotBeNull().Count.ShouldBe(2);
        read.StepsAfter.ShouldBeNull();
    }

    private sealed class AsJson : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) => JsonSerializer.Serialize(x) == JsonSerializer.Serialize(y);

        public int GetHashCode(object of) => JsonSerializer.Serialize(of).GetHashCode();
    }

    // A run summarised while its worker was at work is drawn so on a reload, on the worker's call its
    // summary keeps the mark of, as the page was told while it streamed.
    [Fact]
    public async Task GetHistoryAsync_ARunSummarisedWhileItsWorkerWasAtWork_SaysSoOnTheWorkersCall()
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out var chatId);
        var run = new WorkerRunKey(parent, "0a1b2c3d").ToString();
        await store.AppendMessagesAsync(parent.ToString(), ATurnThatRan("call-1"));
        await store.AppendMessagesAsync(run, ARun("call-1"));
        await store.KeepAsync(
            run,
            ConversationCompaction.AfterCall("w1", "one look done") with
            {
                Marks = new Dictionary<string, CompactionMark> { ["w1"] = new(212_000, 31_000) }
            },
            default);

        var history = await store.GetHistoryAsync("agent-runs", chatId, 0);

        var call = history[^1].Steps.ShouldNotBeNull().ShouldHaveSingleItem().Tool.ShouldNotBeNull();
        call.Compacted.ShouldBeNull();
        call.Steps.ShouldNotBeNull().Select(s => s.Tool?.Compacted).ShouldBe([null, new CompactionMark(212_000, 31_000)]);
    }

    // A run continued is one line with a part for each call that added to it.
    [Fact]
    public async Task GetHistoryAsync_ARunContinued_DrawsEachCallWithItsOwnPart()
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out var chatId);
        var run = new WorkerRunKey(parent, "0a1b2c3d").ToString();
        await store.AppendMessagesAsync(parent.ToString(), [.. ATurnThatRan("call-1"), .. ATurnThatRan("call-2")]);
        await store.AppendMessagesAsync(run, ARun("call-1"));
        var more = new ChatMessage(ChatRole.User, "and the blue one?");
        more.SetWorkerCallId("call-2");
        await store.AppendMessagesAsync(run,
            [more, new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("the other shelf")]), new ChatMessage(ChatRole.Assistant, "b.txt")]);

        var history = await store.GetHistoryAsync("agent-runs", chatId, 0);

        var calls = history.SelectMany(h => h.Steps ?? []).Select(s => s.Tool).OfType<ToolCallStep>().ToList();
        calls.Select(c => c.CallId).ShouldBe(["call-1", "call-2"]);
        calls[0].Steps.ShouldNotBeNull().Count.ShouldBe(2);
        calls[1].Steps.ShouldNotBeNull().ShouldHaveSingleItem().Reasoning.ShouldBe("the other shelf");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConversationDeletedOrCleared_TakesItsRunsWithIt(bool cleared)
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out _);
        var run = new WorkerRunKey(parent, "0a1b2c3d").ToString();
        await store.AppendMessagesAsync(parent.ToString(), ATurnThatRan("call-1"));
        await store.AppendMessagesAsync(run, ARun("call-1"));

        await (cleared ? store.ClearAsync(parent) : store.DeleteAsync(parent));

        (await store.GetMessagesAsync(run)).ShouldBeNull();
    }

    // The turn a deletion stopped is still winding down, its worker with it.
    [Fact]
    public async Task ARunOfADeletedConversation_IsNotKept()
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out _);
        var run = new WorkerRunKey(parent, "0a1b2c3d").ToString();
        await store.AppendMessagesAsync(parent.ToString(), ATurnThatRan("call-1"));
        await store.DeleteAsync(parent);

        await store.AppendMessagesAsync(run, ARun("call-1"));

        (await store.GetMessagesAsync(run)).ShouldBeNull();
    }

    // One expiry for every key a conversation owns: a run would otherwise be purged out from under a
    // conversation still written to.
    [Fact]
    public async Task AWriteToAConversation_KeepsItsRunsAsLongAsItself()
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out _);
        var run = new WorkerRunKey(parent, "0a1b2c3d").ToString();
        await store.AppendMessagesAsync(run, ARun("call-1"));
        var db = redisFixture.Connection.GetDatabase();
        await db.KeyExpireAsync(run, TimeSpan.FromMinutes(1));

        await store.AppendMessagesAsync(parent.ToString(), ATurnThatRan("call-1"));

        (await db.KeyTimeToLiveAsync(run)).ShouldNotBeNull().ShouldBeGreaterThan(TimeSpan.FromDays(300));
    }

    [Fact]
    public async Task AForkOfAConversation_HasItsRuns_AndTheyAreItsOwn()
    {
        var store = NewStore();
        var parent = Conversation("agent-runs", out _);
        var fork = Conversation("agent-runs", out var forkChat);
        await store.AppendMessagesAsync(parent.ToString(), ATurnThatRan("call-1"));
        await store.AppendMessagesAsync(new WorkerRunKey(parent, "0a1b2c3d").ToString(), ARun("call-1"));
        await store.AppendMessagesAsync(fork.ToString(), ATurnThatRan("call-1"));

        await store.CopyRunsAsync(parent, fork);
        await store.DeleteAsync(parent);

        (await store.GetMessagesAsync(new WorkerRunKey(fork, "0a1b2c3d").ToString())).ShouldNotBeNull().Length.ShouldBe(4);
        var history = await store.GetHistoryAsync("agent-runs", forkChat, 0);
        history[^1].Steps.ShouldNotBeNull().ShouldHaveSingleItem().Tool.ShouldNotBeNull().Steps.ShouldNotBeNull().Count.ShouldBe(2);
    }
}