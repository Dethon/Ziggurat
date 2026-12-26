using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.Exceptions;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A turn that fails — the household's key refused, out of credit, the model erroring — is kept in the
// conversation as the person's message and what they were told, so the conversation they come back to
// shows both. The model never reads a failed turn back, and a retry of it takes its place rather than
// standing beside it.
public class FailedTurnHistoryTests
{
    private const string Key = "conversation-key";
    private const string Refusal = "OpenRouter refused your household's key, so its assistant could not answer.";

    private readonly List<ChatMessage> _stored = [];
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly List<int> _dropped = [];

    public FailedTurnHistoryTests()
    {
        _store.Setup(s => s.GetMessagesAsync(Key)).ReturnsAsync(() => _stored.Count == 0 ? null : [.. _stored]);
        _store.Setup(s => s.AppendMessagesAsync(Key, It.IsAny<IReadOnlyList<ChatMessage>>()))
            .Callback<string, IReadOnlyList<ChatMessage>>((_, messages) => _stored.AddRange(messages))
            .Returns(Task.CompletedTask);
        _store.Setup(s => s.DropTailAsync(Key, It.IsAny<int>()))
            .Callback<string, int>((_, count) =>
            {
                _dropped.Add(count);
                _stored.RemoveRange(_stored.Count - count, count);
            })
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task AFailedTurn_KeepsThePersonsMessage_AndWhatTheyWereTold_BothMarkedFailed()
    {
        _stored.AddRange([new ChatMessage(ChatRole.User, "earlier"), new ChatMessage(ChatRole.Assistant, "answered")]);

        await RunAsync(new ThrowingClient(new TurnRefusedException(Refusal)), "Hola");

        _stored.Select(m => (m.Role, m.Text, m.IsFailedTurn())).ShouldBe(
        [
            (ChatRole.User, "earlier", false),
            (ChatRole.Assistant, "answered", false),
            (ChatRole.User, "Hola", true),
            (ChatRole.Assistant, Refusal, true)
        ]);
    }

    [Fact]
    public async Task AnErrorThatIsNotARefusal_IsKeptInTheWordsTheReplyShowedIt()
    {
        await RunAsync(new ThrowingClient(new InvalidOperationException("the provider fell over")), "Hola");

        _stored.Last().Text.ShouldBe("An error occurred: the provider fell over");
        _stored.Last().IsFailedTurn().ShouldBeTrue();
    }

    // A stopped turn is no failure: the person's message is kept as said, and nothing is marked failed.
    [Fact]
    public async Task AStoppedTurn_IsNotKeptAsFailed()
    {
        await RunAsync(new ThrowingClient(new OperationCanceledException()), "Hola");

        _stored.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("Hola", false)]);
    }

    // Two failed turns one after another are two turns: retrying the second takes its place alone, and the
    // first stays where it is, still failed and never read by the model. Only one turn's own messages (steers
    // that went in together) are retried by its last.
    [Fact]
    public async Task ARetryOfTheSecondOfTwoFailedTurns_TakesItsPlaceAlone()
    {
        await RunAsync(new ThrowingClient(new TurnRefusedException(Refusal)), "Hola");
        await RunAsync(new ThrowingClient(new TurnRefusedException(Refusal)), "Otra cosa");
        var client = new RecordingClient();

        await RunAsync(client, "Otra cosa");

        client.Seen.Select(m => m.Text).ShouldBe(["Otra cosa"]);
        _dropped.ShouldBe([2]);
        _stored.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("Hola", true), (Refusal, true), ("Otra cosa", false), ("answer", false)]);
    }

    // A turn that fails after it already said or did something keeps that as a stopped turn does: as said,
    // read by the model, marked where it was cut off. Only what the person was told of the failure is failed.
    [Fact]
    public async Task AFailureAfterWords_KeepsTheWords_MarkedInterrupted_AndTheErrorAfterThem()
    {
        await RunCollectingAsync(new FailsAfter([new TextContent("Once upon ")]), "Hola");

        _stored.Select(m => (m.Role.Value, m.Text, m.IsInterrupted(), m.IsFailedTurn())).ShouldBe(
        [
            ("user", "Hola", false, false),
            ("assistant", "Once upon ", true, false),
            ("assistant", "An error occurred: the provider fell over", false, true)
        ]);
        Continuation.CanCarryOn(_stored).ShouldBeTrue();
    }

    [Fact]
    public async Task AFailureAfterAToolRan_KeepsTheCallWithItsResult()
    {
        await RunCollectingAsync(new FailsOnceTheToolAnswered(), "Hola", AIFunctionFactory.Create(() => "found", "lookup"));

        _stored.Select(m => (m.Role.Value, m.IsInterrupted(), m.IsFailedTurn())).ShouldBe(
            [("user", false, false), ("assistant", false, false), ("tool", true, false), ("assistant", false, true)]);
        Continuation.CanCarryOn(_stored).ShouldBeTrue();
    }

    // An error the turn went on past is kept beside the result it came after, never as a message of its own:
    // that would be a message of the reply its reader is shown nowhere, on which a stopped turn would end.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnErrorTheTurnWentOnPast_IsKeptOnTheResultItCameAfter(bool stoppedRightAfter)
    {
        await RunCollectingAsync(new GoesOnPastAnError(stoppedRightAfter), "Hola", AIFunctionFactory.Create(() => "found", "lookup"));

        _stored.Select(m => m.Role.Value).ShouldBe(stoppedRightAfter ? ["user", "assistant", "tool"] : ["user", "assistant", "tool", "assistant"]);
        _stored[2].Contents.OfType<ErrorContent>().ShouldHaveSingleItem().Message.ShouldBe("overloaded");
        _stored.ShouldAllBe(m => !m.IsFailedTurn());
        _stored[^1].IsInterrupted().ShouldBe(stoppedRightAfter);
        Continuation.CanCarryOn(_stored).ShouldBe(stoppedRightAfter);
    }

    // A turn carried on from a round of tools may meet one before it has a message to keep it on.
    [Fact]
    public async Task AnErrorBeforeAnythingWasSaid_IsKeptOnWhatWasSaidNext()
    {
        await RunCollectingAsync(new SaysInMessages([TemporaryError.After("c0", new ErrorContent("overloaded"))], [new TextContent("Hi.")]), "Hola");

        _stored.Select(m => m.Role.Value).ShouldBe(["user", "assistant"]);
        _stored[1].Contents.Select(c => c.GetType()).ShouldBe([typeof(ErrorContent), typeof(TextContent)]);
    }

    // A call with no answer is no conversation a model can continue: with nothing else said, the turn failed
    // whole, as one that failed before a word.
    [Fact]
    public async Task AFailureAfterACallWithNoAnswer_IsAFailedTurn()
    {
        await RunCollectingAsync(new FailsAfter([new FunctionCallContent("c1", "lookup")]), "Hola");

        _stored.Select(m => (m.Role.Value, m.IsFailedTurn())).ShouldBe([("user", true), ("assistant", true)]);
    }

    [Fact]
    public async Task TheNextTurn_ReadsWhatTheFailedTurnSaid_NotItsError()
    {
        await RunCollectingAsync(new FailsAfter([new TextContent("Once upon ")]), "Hola");
        var next = new RecordingClient();

        await RunAsync(next, "sigue");

        next.Seen.Select(m => m.Text).ShouldBe(["Hola", "Once upon ", "sigue"]);
    }

    // The page retries such a turn as a Continue (it ends cut off), which takes the error's place: the
    // conversation reads as one reply carried on, not one with a failure in its middle.
    [Fact]
    public async Task AContinueAfterIt_TakesTheErrorsPlace()
    {
        await RunCollectingAsync(new FailsAfter([new TextContent("Once upon ")]), "Hola");
        var ask = new ChatMessage(ChatRole.User, Continuation.Instruction);
        ask.MarkContinuation();

        await RunAsync(new RecordingClient(), ask);

        _dropped.ShouldBe([1]);
        _stored.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("Hola", false), ("Once upon ", false), (Continuation.Instruction, false), ("answer", false)]);
    }

    // A skill loaded ahead of the answer stands between the words and the error: it is the failed turn's, and
    // goes with it, or the retry stood beside the turn it retried and the conversation said the words twice.
    [Fact]
    public async Task ARetryOfATurnASkillWasLoadedInto_TakesTheWholeTurnsPlace()
    {
        await RunAsync(new ThrowingClient(new TurnRefusedException(Refusal)), "Hola", new PreloadedSkill());

        await RunAsync(new RecordingClient(), "Hola", new PreloadedSkill());

        _dropped.ShouldBe([4]);
        _stored.Select(m => (m.Role.Value, m.Text, m.IsFailedTurn())).ShouldBe(
            [("user", "Hola", false), ("assistant", "", false), ("tool", "", false), ("assistant", "answer", false)]);
    }

    // A skill loaded into the Continue is no word of anybody's: it carries the turn on all the same.
    [Fact]
    public async Task AContinueASkillWasLoadedInto_TakesTheErrorsPlace()
    {
        await RunCollectingAsync(new FailsAfter([new TextContent("Once upon ")]), "Hola");
        var ask = new ChatMessage(ChatRole.User, Continuation.Instruction);
        ask.MarkContinuation();

        await RunAsync(new RecordingClient(), ask, new PreloadedSkill());

        _dropped.ShouldBe([1]);
        _stored.ShouldAllBe(m => !m.IsFailedTurn());
    }

    // Anything else sent after it leaves the error where it is, as after any failed turn.
    [Fact]
    public async Task AnotherMessageAfterIt_LeavesTheErrorWhereItIs()
    {
        await RunCollectingAsync(new FailsAfter([new TextContent("Once upon ")]), "Hola");

        await RunAsync(new RecordingClient(), "otra cosa");

        _dropped.ShouldBeEmpty();
        _stored.Select(m => m.Text).ShouldBe(
            ["Hola", "Once upon ", "An error occurred: the provider fell over", "otra cosa", "answer"]);
    }

    // As McpAgent runs a turn: what streams is handed to the history as it passes.
    private async Task RunCollectingAsync(IChatClient client, string text, AITool? tool = null)
    {
        var history = new RedisChatMessageStore(_store.Object);
        var agent = client.AsAIAgent(new ChatClientAgentOptions
        {
            ChatHistoryProvider = history,
            ChatOptions = new ChatOptions { Tools = tool is null ? [] : [tool] }
        });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        history.BeginCollecting(session);
        try
        {
            await foreach (var update in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, text)], session))
            {
                history.Collect(session, update);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
        }
    }

    private Task RunAsync(IChatClient client, string text, params AIContextProvider[] beside) =>
        RunAsync(client, new ChatMessage(ChatRole.User, text), beside);

    private async Task RunAsync(IChatClient client, ChatMessage message, params AIContextProvider[] beside)
    {
        var history = new RedisChatMessageStore(_store.Object);
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatHistoryProvider = history, AIContextProviders = beside });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, Key);
        try
        {
            await foreach (var _ in agent.RunStreamingAsync([message], session))
            {
            }
        }
        catch (Exception)
        {
            // What the turn's caller is told is the reply's business; what is kept is the store's.
        }
    }

    // The pair a load leaves, as SkillsProvider hands it.
    private sealed class PreloadedSkill : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(
            InvokingContext context, CancellationToken cancellationToken = default) =>
            new(new AIContext
            {
                Messages =
                [
                    new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("host-1", "load_skill")]),
                    new ChatMessage(ChatRole.Tool, [new FunctionResultContent("host-1", "how to")])
                ]
            });
    }

    private sealed class ThrowingClient(Exception failure) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw failure;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw failure;
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // Calls its tool, and, asked again with the tool's answer, fails. The tool is a real one the agent's own
    // loop calls, as in a turn.
    private sealed class FailsOnceTheToolAnswered : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (messages.Any(m => m.Contents.Any(c => c is FunctionResultContent)))
            {
                throw new InvalidOperationException("the provider fell over");
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("c1", "lookup")]) { MessageId = "m1" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // Calls its tool, says an error the turn goes on past in a message of its own, and then answers, or is stopped.
    private sealed class GoesOnPastAnError(bool stopped) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (!messages.Any(m => m.Contents.Any(c => c is FunctionResultContent)))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("c1", "lookup")]) { MessageId = "m1" };
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [TemporaryError.After("c1", new ErrorContent("overloaded"))]) { MessageId = "m2" };
            if (stopped)
            {
                throw new OperationCanceledException();
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Found it.")]) { MessageId = "m3" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // Streams each batch as a message of its own.
    private sealed class SaysInMessages(params IReadOnlyList<AIContent>[] batches) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var (at, batch) in batches.Index())
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [.. batch]) { MessageId = $"m{at}" };
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // Streams each batch as one update, then fails as a provider falling over mid-reply does.
    private sealed class FailsAfter(params IReadOnlyList<AIContent>[] batches) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var batch in batches)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [.. batch]) { MessageId = "m1" };
                await Task.Yield();
            }

            throw new InvalidOperationException("the provider fell over");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingClient : IChatClient
    {
        public List<ChatMessage> Seen { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Seen.AddRange(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Seen.AddRange(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "answer");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}