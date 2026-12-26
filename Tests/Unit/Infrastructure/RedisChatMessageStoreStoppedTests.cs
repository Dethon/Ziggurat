using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Prompts;
using Infrastructure.Agents.ChatClients;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A reply the person stopped was said as far as it got: the turn keeps the person's message and what
// streamed before the stop, marked interrupted, and the model reads it from then on. A tool call is
// kept only with its result, since a call with no answer is no conversation the model can continue.
public class RedisChatMessageStoreStoppedTests
{
    private const string Key = "conversation-key";

    private readonly List<ChatMessage> _stored = [];
    private readonly Mock<IThreadStateStore> _store = new();

    public RedisChatMessageStoreStoppedTests()
    {
        _store.Setup(s => s.GetMessagesAsync(Key)).ReturnsAsync(() => _stored.Count == 0 ? null : [.. _stored]);
        _store.Setup(s => s.AppendMessagesAsync(Key, It.IsAny<IReadOnlyList<ChatMessage>>()))
            .Callback<string, IReadOnlyList<ChatMessage>>((_, messages) => _stored.AddRange(messages))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task AStopMidText_KeepsWhatWasSaid_MarkedInterrupted()
    {
        await StopAfterAsync(new Scripted([new TextContent("Once upon ")], [new TextContent("a time")]), updatesRead: 1);

        _stored.Select(m => (m.Role.Value, m.Text, m.IsInterrupted())).ShouldBe(
            [("user", "hola", false), ("assistant", "Once upon ", true)]);
    }

    // A stop that lands as the last word arrives finds a reply that ended: the run's token is cancelled but
    // nothing threw. Once in a loaded run such a turn was kept nowhere, its write refused by the cancelled
    // token. It is a whole reply, kept as one, unmarked.
    [Fact]
    public async Task AStopAsTheLastWordArrives_KeepsTheWholeReply()
    {
        await StopAfterAsync(new Scripted([new TextContent("Once upon ")], [new TextContent("a time")]), updatesRead: 2);

        _stored.Select(m => (m.Role.Value, m.Text, m.IsInterrupted())).ShouldBe(
            [("user", "hola", false), ("assistant", "Once upon a time", false)]);
    }

    // A stream cut by the stop may say so as a broken connection rather than a cancellation; the turn was still
    // stopped, and is kept as one, not lost to the write the cancelled token refuses.
    [Fact]
    public async Task AStopTheStreamReportsAsAFailure_KeepsWhatWasSaid_MarkedInterrupted()
    {
        await StopAfterAsync(new BrokenByTheStop(new TextContent("Once upon ")), updatesRead: 1);

        _stored.Select(m => (m.Role.Value, m.Text, m.IsInterrupted())).ShouldBe(
            [("user", "hola", false), ("assistant", "Once upon ", true)]);
    }

    [Fact]
    public async Task AStopBeforeAnyText_KeepsThePersonsMessageAlone()
    {
        await StopAfterAsync(new Scripted([new TextReasoningContent("thinking")], [new TextContent("never")]), updatesRead: 0);

        _stored.Select(m => m.Role.Value).ShouldBe(["user"]);
    }

    [Fact]
    public async Task AStopAfterAToolCall_KeepsEveryCallWithItsResult()
    {
        await StopAfterAsync(
            new Scripted([new TextContent("Let me look. "), new FunctionCallContent("c1", "lookup")], [new TextContent("never")]),
            updatesRead: 1);

        var calls = _stored.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId);
        var results = _stored.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId);
        calls.ShouldBeSubsetOf(results);
        _stored[0].Text.ShouldBe("hola");
    }

    // Stopped while it worked, before a word of its answer: the rounds that finished are kept, and the
    // last of what was kept says the turn was cut, or nothing would say it can be carried on.
    [Fact]
    public async Task AStopBetweenToolCalls_BeforeAnyWord_MarksTheLastResultKept()
    {
        await StopOnceTheToolAnsweredAsync(new FunctionCallContent("c1", "lookup"));

        _stored.Select(m => (m.Role.Value, m.IsInterrupted())).ShouldBe(
            [("user", false), ("assistant", false), ("tool", true)]);
        Continuation.CanCarryOn(_stored).ShouldBeTrue();
    }

    // Its words came before the calls it finished: the mark stays on the words, which is where a page
    // shows a reply was stopped.
    [Fact]
    public async Task AStopBetweenToolCalls_AfterItsWords_MarksTheWords()
    {
        await StopOnceTheToolAnsweredAsync(new TextContent("Let me look. "), new FunctionCallContent("c1", "lookup"));

        _stored.Select(m => (m.Role.Value, m.IsInterrupted())).ShouldBe(
            [("user", false), ("assistant", true), ("tool", false)]);
        Continuation.CanCarryOn(_stored).ShouldBeTrue();
    }

    // A provider may refuse a call whose reasoning was taken from it, so the reasoning beside a kept call
    // stays.
    [Fact]
    public async Task AStopAfterAToolCall_KeepsTheReasoningThatLedToIt()
    {
        await StopAfterAsync(
            new Scripted([new TextReasoningContent("I should look"), new FunctionCallContent("c1", "lookup")], [new TextContent("never")]),
            updatesRead: 1);

        var withCall = _stored.Single(m => m.Contents.OfType<FunctionCallContent>().Any());
        withCall.Contents.OfType<TextReasoningContent>().ShouldHaveSingleItem();
    }

    // Deleting a topic, or clearing a chat, stops its reply and removes the conversation at once; the
    // stopped turn kept after that would bring back what the person removed.
    [Fact]
    public async Task AStoppedTurn_WhoseConversationWasRemovedMeanwhile_IsNotKept()
    {
        _stored.AddRange([new ChatMessage(ChatRole.User, "earlier"), new ChatMessage(ChatRole.Assistant, "answered")]);
        _store.Setup(s => s.GetMessageCountAsync(Key)).ReturnsAsync(() => _stored.Count);
        _store.Setup(s => s.GetTailMessagesAsync(Key, 1)).ReturnsAsync(() => _stored.Count == 0 ? null : [_stored[^1]]);

        await StopAfterAsync(new Scripted([new TextContent("Once upon ")], [new TextContent("a time")]), updatesRead: 1,
            whileStopping: () => _stored.Clear());

        _stored.ShouldBeEmpty();
        _logs.Messages.ShouldContain(said => said.Contains("not kept") && said.Contains("moved on or gone"));
    }

    // The first turn of a conversation has no line to compare: its topic deleted is the conversation gone.
    [Fact]
    public async Task AStoppedFirstTurn_WhoseTopicWasDeletedMeanwhile_IsNotKept()
    {
        const string topicKey = "agent-key:jonas:7:42";
        _store.Setup(s => s.GetMessagesAsync(topicKey)).ReturnsAsync((ChatMessage[]?)null);
        _store.Setup(s => s.AppendMessagesAsync(topicKey, It.IsAny<IReadOnlyList<ChatMessage>>()))
            .Callback<string, IReadOnlyList<ChatMessage>>((_, messages) => _stored.AddRange(messages))
            .Returns(Task.CompletedTask);

        await StopAfterAsync(new Scripted([new TextContent("Once upon ")], [new TextContent("a time")]), updatesRead: 1,
            key: topicKey);

        _stored.ShouldBeEmpty();
    }

    // Messages no run took (a stop's drawn messages, a turn that never set up) are kept at the end of the line
    // as the conversation group hands them over, after the stop's teardown: a conversation deleted or cleared
    // meanwhile keeps nothing of them, as a stopped turn keeps nothing, rather than be written again.
    // Unlike a stopped turn's keep, not refused for a line another writer moved since (a fire's group delivering
    // into the conversation): the messages are on the person's page all the same.
    [Theory]
    [InlineData("left as it was")]
    [InlineData("removed")]
    [InlineData("added to by another")]
    public async Task MessagesNoRunTook_AreKeptOnlyWhileTheConversationIsStillThere(string meanwhile)
    {
        _store.Setup(s => s.GetMessageCountAsync(Key)).ReturnsAsync(() => _stored.Count);
        _store.Setup(s => s.GetTailMessagesAsync(Key, 1)).ReturnsAsync(() => _stored.Count == 0 ? null : [_stored[^1]]);
        var (history, session) = await SessionAsync(Key);
        await RunAsync(history, session, new Scripted([new TextContent("ok")]), "hola");
        switch (meanwhile)
        {
            case "removed":
                _stored.Clear();
                break;
            case "added to by another":
                _stored.Add(new ChatMessage(ChatRole.Assistant, "the oven is on"));
                break;
        }

        await history.KeepUnansweredAsync(session, [new ChatMessage(ChatRole.User, "and in red")], new TurnEnding.Stopped());

        _stored.Select(m => m.Text).ShouldBe(meanwhile switch
        {
            "removed" => [],
            "added to by another" => ["hola", "ok", "the oven is on", "and in red"],
            _ => ["hola", "ok", "and in red"]
        });
    }

    // A conversation whose first message was stopped before any run read it: its topic deleted meanwhile is
    // the conversation gone, as for a stopped first turn.
    [Fact]
    public async Task MessagesNoRunTook_OfAConversationNothingRead_AreNotKeptOnceItsTopicWasDeleted()
    {
        const string topicKey = "agent-key:jonas:7:42";
        _store.Setup(s => s.AppendMessagesAsync(topicKey, It.IsAny<IReadOnlyList<ChatMessage>>()))
            .Callback<string, IReadOnlyList<ChatMessage>>((_, messages) => _stored.AddRange(messages))
            .Returns(Task.CompletedTask);
        var (history, session) = await SessionAsync(topicKey);

        await history.KeepUnansweredAsync(session, [new ChatMessage(ChatRole.User, "hola")], new TurnEnding.Stopped());

        _stored.ShouldBeEmpty();
    }

    // The next turn's model reads what was said before the stop.
    [Fact]
    public async Task TheNextTurn_ReadsTheInterruptedReply()
    {
        await StopAfterAsync(new Scripted([new TextContent("Once upon ")], [new TextContent("a time")]), updatesRead: 1);
        var next = new Scripted([new TextContent("ok")]);

        await RunAsync(next, "sigue");

        next.Seen.Select(m => m.Text).ShouldBe(["hola", "Once upon ", "sigue"]);
    }

    // A turn worked persistently ends by its person's stop, and its conversation's summary ends on one of
    // its rounds (CompactedConversation): the turn after must still find that round, or it reads the
    // whole conversation again exactly where a summary matters most.
    [Fact]
    public async Task TheNextTurn_StillFindsTheRoundASummaryEndedOn()
    {
        await StopAfterAsync(
            new Scripted(
                [new FunctionCallContent("c1", "lookup")], [new FunctionResultContent("c1", "found")], [new TextContent("never")]),
            updatesRead: 2);
        var next = new Scripted([new TextContent("ok")]);

        await RunAsync(next, "sigue");

        var read = CompactedConversation.AsRead(next.Seen, ConversationCompaction.AfterCall("c1", "what was done"));
        read[0].Text.ShouldBe(CompactionPrompt.Summarised("what was done"));
        read[1].Text.ShouldBe("hola");
        read[^1].Text.ShouldBe("sigue");
        read.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ShouldBeEmpty();
    }

    // /compact's summary ends with its own turn, found again by the name the conversation group gave the
    // ask before it was kept: the turn after must read neither the ask nor what the host answered it.
    [Fact]
    public async Task TheNextTurn_FindsTheTurnASummaryEndedWith_ByTheNameItWasKeptUnder()
    {
        var (history, session) = await SessionAsync(Key);
        await RunAsync(history, session, new Scripted([new TextContent("Once upon a time")]), "hola");
        var ask = new ChatMessage(ChatRole.User, "/compact");
        ask.MarkCompaction();
        ask.SetEntryId("ask-1");
        var agent = new Scripted([new TextContent("Conversation summarised.")])
            .AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        await agent.RunStreamingAsync([ask], session).ToListAsync();
        var next = new Scripted([new TextContent("ok")]);

        await RunAsync(history, session, next, "sigue");

        CompactedConversation.AsRead(next.Seen, ConversationCompaction.OfTurn("ask-1", "what was done")).Select(m => m.Text)
            .ShouldBe(["hola", CompactionPrompt.SummarisedAfterWords("what was done"), "sigue"]);
    }

    // A summary written before a turn's first request ends with the turn before, by the name its message
    // was kept under: the store names every message it keeps, so the next turn finds that one.
    [Fact]
    public async Task TheNextTurn_FindsTheTurnBeforeIt_ByTheNameTheStoreKeptItsMessageUnder()
    {
        var (history, session) = await SessionAsync(Key);
        await RunAsync(history, session, new Scripted([new TextContent("Once upon a time")]), "hola");
        var next = new Scripted([new TextContent("ok")]);

        await RunAsync(history, session, next, "sigue");

        var (through, from) = CompactedConversation.BeforeTurn(next.Seen).ShouldNotBeNull();
        from.ShouldBe(next.Seen.Count - 1);
        CompactedConversation.AsRead(next.Seen, ConversationCompaction.OfTurn(through, "what was done")).Select(m => m.Text)
            .ShouldBe(["hola", CompactionPrompt.SummarisedAfterWords("what was done"), "sigue"]);
    }

    // A reply that ran out of room to say more is cut off as surely as a stopped one, and is marked so.
    [Fact]
    public async Task AReplyEndedByTheOutputLimit_IsMarkedInterrupted()
    {
        var history = new RedisChatMessageStore(_store.Object);
        var agent = new LengthClient().AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        history.BeginCollecting(session);

        await foreach (var update in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hola")], session))
        {
            history.Collect(session, update);
        }

        _stored.Select(m => (m.Text, m.IsInterrupted())).ShouldBe([("hola", false), ("Once upon", true)]);
    }

    [Fact]
    public async Task AReplyThatEnded_IsNotInterrupted()
    {
        await RunAsync(new Scripted([new TextContent("ok")]), "hola");

        _stored.ShouldAllBe(m => !m.IsInterrupted());
    }

    private sealed class LengthClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Once upon") { MessageId = "m1" };
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Length, MessageId = "m1" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // What a stopped turn not kept says, which nothing else does.
    private readonly CapturingLoggerProvider _logs = new(LogLevel.Information);

    private async Task StopAfterAsync(IChatClient client, int updatesRead, Action? whileStopping = null, string key = Key)
    {
        using var cts = new CancellationTokenSource();
        var history = new RedisChatMessageStore(_store.Object, logger: _logs.CreateLogger(nameof(RedisChatMessageStore)));
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, key);
        history.BeginCollecting(session);
        var read = 0;
        try
        {
            await foreach (var update in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hola")], session, cancellationToken: cts.Token))
            {
                history.Collect(session, update);
                if (++read >= Math.Max(1, updatesRead))
                {
                    whileStopping?.Invoke();
                    await cts.CancelAsync();
                }
            }
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
        }
    }

    // Stopped while the model is quiet after its tool answered: the round that finished is all there is.
    // The tool is a real one the agent's own loop calls, so the stop lands in the request that follows
    // its answer, as a person's does.
    private async Task StopOnceTheToolAnsweredAsync(params AIContent[] firstRound)
    {
        using var cts = new CancellationTokenSource();
        var client = new QuietAfterItsTool(firstRound);
        var history = new RedisChatMessageStore(_store.Object);
        var agent = client.AsAIAgent(new ChatClientAgentOptions
        {
            ChatHistoryProvider = history,
            ChatOptions = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "found", "lookup")] }
        });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        history.BeginCollecting(session);
        _ = client.Quiet.ContinueWith(_ => cts.Cancel(), TaskScheduler.Default);
        try
        {
            await foreach (var update in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hola")], session, cancellationToken: cts.Token))
            {
                history.Collect(session, update);
            }
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
        }
    }

    private async Task<(RedisChatMessageStore History, AgentSession Session)> SessionAsync(string key)
    {
        var history = new RedisChatMessageStore(_store.Object);
        var session = await new Scripted().AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history })
            .CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, key);
        return (history, session);
    }

    private static async Task RunAsync(RedisChatMessageStore history, AgentSession session, IChatClient client, string text)
    {
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        await foreach (var _ in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, text)], session))
        {
        }
    }

    private async Task RunAsync(IChatClient client, string text)
    {
        var history = new RedisChatMessageStore(_store.Object);
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        await foreach (var _ in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, text)], session))
        {
        }
    }

    // Streams its words, then fails the way a connection torn down by the stop does.
    private sealed class BrokenByTheStop(AIContent said) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [said]) { MessageId = "m1" };
            await Task.Yield();
            throw cancellationToken.IsCancellationRequested
                ? new IOException("The response ended prematurely.")
                : new InvalidOperationException("never stopped");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // Says its first round, then, asked again with its tool's answer, says nothing until it is stopped.
    private sealed class QuietAfterItsTool(IReadOnlyList<AIContent> firstRound) : IChatClient
    {
        private readonly TaskCompletionSource _quiet = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Quiet => _quiet.Task;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (messages.Any(m => m.Contents.Any(c => c is FunctionResultContent)))
            {
                _quiet.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [.. firstRound]) { MessageId = "m1" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // Streams each batch of contents as one update, waiting between batches for a stop that may come.
    private sealed class Scripted(params IReadOnlyList<AIContent>[] batches) : IChatClient
    {
        public List<ChatMessage> Seen { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Seen.AddRange(messages);
            foreach (var batch in batches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A round's results come as the tool's own message, as the function-invoking client streams them.
                yield return batch.All(c => c is FunctionResultContent)
                    ? new ChatResponseUpdate(ChatRole.Tool, [.. batch]) { MessageId = "t1" }
                    : new ChatResponseUpdate(ChatRole.Assistant, [.. batch]) { MessageId = "m1" };
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}