#pragma warning disable MAAI001 // ChatHistoryProvider.InvokingContext/InvokedContext are evaluation-only APIs
using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// When the history provider reads and writes, as the agent framework calls it. What it writes of a turn is
// TurnOnLineTests', and how Redis holds it TurnsKeptInRedisTests'.
public class RedisChatMessageStoreTests
{
    private const string Key = "conversation-key";

    private static ChatMessage Hola => new(ChatRole.User, "hola");

    private readonly List<string> _calls = [];
    private readonly List<ChatMessage> _kept = [];
    private readonly Mock<IThreadStateStore> _store = new();

    public RedisChatMessageStoreTests()
    {
        _store.Setup(s => s.MarkTurnInFlightAsync(Key, It.IsAny<TimeSpan>()))
            .Callback(() => _calls.Add("mark")).Returns(Task.CompletedTask);
        _store.Setup(s => s.ClearTurnInFlightAsync(Key))
            .Callback(() => _calls.Add("clear")).Returns(Task.CompletedTask);
        _store.Setup(s => s.GetMessagesAsync(Key))
            .Callback(() => _calls.Add("read")).ReturnsAsync((ChatMessage[]?)null);
        _store.Setup(s => s.AppendMessagesAsync(Key, It.IsAny<IReadOnlyList<ChatMessage>>()))
            .Callback<string, IReadOnlyList<ChatMessage>>((_, messages) =>
            {
                _calls.Add("append");
                _kept.AddRange(messages);
            }).Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task InvokingAsync_WithNoState_UsesGuidKey()
    {
        var store = new RedisChatMessageStore(_store.Object);

        await store.InvokingAsync(
            new ChatHistoryProvider.InvokingContext(new Mock<AIAgent>().Object, new Mock<AgentSession>().Object, []),
            CancellationToken.None);

        _store.Verify(s => s.GetMessagesAsync(It.Is<string>(k => IsGuid(k))), Times.Once);
    }

    private static bool IsGuid(string value) => Guid.TryParse(value, out _);

    [Fact]
    public void TryGetStateKey_WhenStateBagContainsEmptyString_ReturnsFalseAndNull()
    {
        var session = CreateSessionWithKey(string.Empty);

        var result = RedisChatMessageStore.TryGetStateKey(session, out var stateKey);

        result.ShouldBeFalse();
        stateKey.ShouldBeNull();
    }

    // A turn marks its conversation in flight before it reads the line and clears the mark once it has
    // written its own, so a person's rewrite is never made between the two and then written over. The mark goes
    // however the turn ended, or every rewrite of the topic is refused until it expires. The line is read once:
    // keeping a turn never costs a read of the whole conversation.
    [Theory]
    [InlineData(Ends.Answered, "once upon")]
    [InlineData(Ends.Stopped, "once ")]
    [InlineData(Ends.Failed, "once |An error occurred: down")]
    public async Task ATurn_IsInFlightFromBeforeItsReadUntilAfterItsWrite_AndKeepsWhatItSaid(Ends ends, string said)
    {
        using var stop = new CancellationTokenSource();
        var history = new RedisChatMessageStore(_store.Object);
        var agent = new TwoWords(ends == Ends.Failed ? new InvalidOperationException("down") : null)
            .AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        try
        {
            await foreach (var _ in history.Keeping(
                               session, [Hola], agent.RunStreamingAsync([Hola], session, cancellationToken: stop.Token)))
            {
                if (ends == Ends.Stopped)
                {
                    await stop.CancelAsync();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            // The caller's to report; the mark and what is kept are the store's.
        }

        _calls.ShouldBe(["mark", "read", "append", "clear"]);
        _kept.Select(m => m.Text).ShouldBe(["hola", .. said.Split('|')]);
    }

    // A turn that failed on its way to the model: the framework tells a history provider of none of it, so the words
    // were nowhere once the page was loaded again, and the conversation stayed marked as answering for hours.
    [Fact]
    public async Task ATurnThatFailsBetweenItsHistoryAndItsModel_IsKept_AndLeavesTheConversationFree()
    {
        var history = new RedisChatMessageStore(_store.Object);
        var agent = new TwoWords(null).AsAIAgent(new ChatClientAgentOptions
        {
            ChatHistoryProvider = history, AIContextProviders = [new Failing()]
        });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);

        var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
            history.Keeping(session, [Hola], agent.RunStreamingAsync([Hola], session)).ToListAsync().AsTask());

        failure.Message.ShouldBe("no skills");
        _calls.ShouldBe(["mark", "read", "append", "clear"]);
        _kept.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("hola", true), ("An error occurred: no skills", true)]);
    }

    private sealed class Failing : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no skills");
    }

    // The person sees their stopped words vanish from the conversation, so why is said, which nothing else does.
    [Fact]
    public async Task AStoppedTurnNotKept_IsSaidWhy_AndLeavesTheConversationFree()
    {
        var logs = new CapturingLoggerProvider(LogLevel.Information);
        var history = new RedisChatMessageStore(_store.Object, logger: logs.CreateLogger(nameof(RedisChatMessageStore)));
        var agent = new TwoWords(null).AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        using var stop = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in history.Keeping(
                               session, [Hola], agent.RunStreamingAsync([Hola], session, cancellationToken: stop.Token),
                               new TurnSteering(() => new TurnEnding.HandedBack())))
            {
                await stop.CancelAsync();
            }
        });

        _calls.ShouldBe(["mark", "read", "clear"]);
        logs.Messages.ShouldContain(m => m.Contains("not kept") && m.Contains("handed back"));
    }

    public enum Ends
    {
        Answered,
        Stopped,
        Failed
    }

    [Fact]
    public async Task KeepingATurn_PublishesItsLatency()
    {
        var publisher = new Mock<IMetricsPublisher>();
        LatencyEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is LatencyEvent l) { captured = l; } });

        await EndAsync(new RedisChatMessageStore(_store.Object, publisher.Object, "conv1"), [new ChatMessage(ChatRole.Assistant, "Hello")]);

        captured.ShouldNotBeNull();
        captured.Stage.ShouldBe(LatencyStage.HistoryStore);
        captured.ConversationId.ShouldBe("conv1");
        captured.DurationMs.ShouldBeGreaterThanOrEqualTo(0);
    }

    // A stop that lands once the turn was taken as answered, as it is written down, finds it settled: nobody
    // else keeps it, so the write waits on nothing the stop cancels.
    [Fact]
    public async Task AStopAsAnAnsweredTurnIsWrittenDown_DoesNotLoseIt()
    {
        using var stop = new CancellationTokenSource();

        await EndAsync(new RedisChatMessageStore(_store.Object), replyReadAsTheStopLands(), stop.Token);

        _kept.Select(m => m.Text).ShouldBe(["Hi", "Hello"]);

        IEnumerable<ChatMessage> replyReadAsTheStopLands()
        {
            stop.Cancel();
            yield return new ChatMessage(ChatRole.Assistant, "Hello");
        }
    }

    // A schedule delivering between a retry's look at the line and its trim: what the line ends on then is the
    // schedule's, so the line is looked at again and the retry goes after it.
    [Fact]
    public async Task ALineAddedToAsARetryIsWrittenDown_LosesNothing_AndTheRetryGoesAfter()
    {
        ChatMessage refused = FailedTurns.Failed(new ChatMessage(ChatRole.Assistant, "refused"));
        _store.Setup(s => s.GetMessagesAsync(Key))
            .ReturnsAsync([FailedTurns.Failed(Said("Hi", name: "u1")), refused]);
        _store.SetupSequence(s => s.GetMessagesFromAsync(Key, 1))
            .ReturnsAsync([refused])
            .ReturnsAsync([refused, new ChatMessage(ChatRole.Assistant, "Time to stretch")]);
        _store.Setup(s => s.DropTailAsync(Key, 2, 2)).ReturnsAsync(false);

        await EndAsync(new RedisChatMessageStore(_store.Object), [new ChatMessage(ChatRole.Assistant, "Hello")], retryOf: "u1");

        _kept.Select(m => m.Text).ShouldBe(["Hi", "Hello"]);
        _store.Verify(s => s.GetMessagesFromAsync(Key, 1), Times.Exactly(2));
        _store.Verify(s => s.DropTailAsync(Key, It.IsAny<int>(), It.IsAny<int>()), Times.Once);
    }

    // A turn as the framework tells the store of it: its history asked for, then its end.
    private static async Task EndAsync(
        RedisChatMessageStore store, IEnumerable<ChatMessage> reply, CancellationToken ct = default, string? retryOf = null)
    {
        var agent = new Mock<AIAgent>().Object;
        var session = CreateSessionWithKey(Key);
        IReadOnlyList<ChatMessage> request = [Said("Hi", retryOf: retryOf)];
        await store.InvokingAsync(new ChatHistoryProvider.InvokingContext(agent, session, request), CancellationToken.None);
        await store.InvokedAsync(new ChatHistoryProvider.InvokedContext(agent, session, request, reply), ct);
    }

    private static ChatMessage Said(string text, string? name = null, string? retryOf = null)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.SetRetryOf(retryOf);
        if (name is not null)
        {
            message.SetEntryId(name);
        }

        return message;
    }

    private static AgentSession CreateSessionWithKey(string key)
    {
        var session = new Mock<AgentSession>().Object;
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, key);
        return session;
    }

    // Says a word, and then the other, unless it is stopped or fails between them.
    private sealed class TwoWords(Exception? failure) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "once ") { MessageId = "m1" };
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                throw failure;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "upon") { MessageId = "m1" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}