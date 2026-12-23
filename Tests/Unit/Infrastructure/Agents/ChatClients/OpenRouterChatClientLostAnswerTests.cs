using System.Runtime.CompilerServices;
using Domain.Conversations;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// An answer whose connection is lost on its way is taken up where it stopped: the person sees one reply, and
// never "An error occurred".
public class OpenRouterChatClientLostAnswerTests
{
    private static readonly ChatMessage[] _asked = [new(ChatRole.User, "tell me a story")];

    [Fact]
    public async Task WordsLostHalfway_AreCarriedOn_AsOneReply()
    {
        var model = new LosingStream(
            Lost(Sealed("A story, then."), Said("Once "), Said("upon ")),
            Lost(Said("a ")),
            Whole(Said("time."), Finish(ChatFinishReason.Stop)));

        var reply = (await AskAsync(model)).ShouldHaveSingleItem();

        reply.Text.ShouldBe("Once upon a time.");
        model.Asked.Count.ShouldBe(3);
        model.Asked[0].Select(m => m.Text).ShouldBe(["tell me a story"]);
        model.Asked[1].Select(m => (m.Role, m.Text)).ShouldBe(
            [(ChatRole.User, "tell me a story"), (ChatRole.Assistant, "Once upon "), (ChatRole.User, Continuation.Instruction)]);
        model.Asked[2][1].Text.ShouldBe("Once upon a ");
        // What it thought before it spoke goes back with its words.
        model.Asked[1][1].Contents.OfType<TextReasoningContent>().ShouldHaveSingleItem().ProtectedData.ShouldBe("seal");
    }

    // Thought begun and not ended is sealed for nobody and can be sent back to nobody.
    [Fact]
    public async Task ThoughtLostBeforeAWord_IsAskedForAgain_AsItWasAsked()
    {
        var model = new LosingStream(
            Lost(new TextReasoningContent("Let me")), Whole(Said("Once upon a time."), Finish(ChatFinishReason.Stop)));

        (await AskAsync(model))[^1].Text.ShouldBe("Once upon a time.");

        model.Asked[1].Select(m => m.Text).ShouldBe(["tell me a story"]);
    }

    [Fact]
    public async Task ThoughtBegunAfterTheLastWord_IsNotSentBack()
    {
        var model = new LosingStream(
            Lost(Said("Once "), new TextReasoningContent("Hmm")), Whole(Said("upon a time."), Finish(ChatFinishReason.Stop)));

        await AskAsync(model);

        model.Asked[1][1].Contents.ShouldHaveSingleItem().ShouldBeOfType<TextContent>().Text.ShouldBe("Once ");
    }

    // A call comes whole or not at all: it is made, and the model goes on from its result.
    [Theory]
    [InlineData("Looking.")]
    [InlineData(null)]
    public async Task ACallThatCameWhole_IsMade_AndNothingIsAskedAgain(string? word)
    {
        AIContent[] said = word is null ? [] : [Said(word)];
        var model = new LosingStream(Lost([.. said, new FunctionCallContent("call-1", "look")]));

        var reply = (await AskAsync(model)).ShouldHaveSingleItem();

        reply.Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().CallId.ShouldBe("call-1");
        model.Asked.Count.ShouldBe(1);
    }

    // A household's own box is asked nothing twice, so its loss is told as the host's: its next round would meet
    // the same box, after a call was made for it.
    [Fact]
    public async Task ACallOfAHostThatIsNotAskedAgain_IsTheFailureItWas()
    {
        var model = new LosingStream(Lost(new FunctionCallContent("call-1", "look")));

        await Should.ThrowAsync<HttpIOException>(() => AskAsync(model, maxRetries: 0));
    }

    [Fact]
    public async Task AnAnswerThatWasOver_LosesNothing()
    {
        var model = new LosingStream(Lost(Said("Done."), Finish(ChatFinishReason.Stop)));

        (await AskAsync(model)).ShouldHaveSingleItem().Text.ShouldBe("Done.");

        model.Asked.Count.ShouldBe(1);
    }

    // Half a document and the rest of it are only sometimes one: what a caller parses is asked for whole or fails.
    [Fact]
    public async Task ADocumentLostHalfway_IsTheFailureItWas_AndOneNotBegunIsAskedForAgain()
    {
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };
        var begun = new LosingStream(Lost(Said("{\"a\":")), Whole(Said("{\"a\":1}")));
        var not = new LosingStream(Lost(), Whole(Said("{\"a\":1}"), Finish(ChatFinishReason.Stop)));

        await Should.ThrowAsync<HttpIOException>(() => AskAsync(begun, options));
        (await AskAsync(not, options))[^1].Text.ShouldBe("{\"a\":1}");

        begun.Asked.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData(1, 2)]
    [InlineData(0, 1)]
    public async Task AnAnswerLostEveryTime_IsAskedForAsOftenAsAnyRequest_AndThenIsTheFailure(int? maxRetries, int asks)
    {
        var model = new LosingStream([.. Enumerable.Range(0, 6).Select(_ => Lost(Said("Once ")))]);

        await Should.ThrowAsync<HttpIOException>(() => AskAsync(model, maxRetries: maxRetries));

        model.Asked.Count.ShouldBe(asks);
    }

    [Fact]
    public async Task AnAnswerThePersonStopped_IsNotAskedForAgain()
    {
        using var stop = new CancellationTokenSource();
        var model = new LosingStream(Lost(Said("Once ")), Whole(Said("upon")));
        var sut = new OpenRouterChatClient(model, "openai/gpt-6.3-astra");

        await Should.ThrowAsync<HttpIOException>(async () =>
        {
            await foreach (var _ in sut.GetStreamingResponseAsync(_asked, ct: stop.Token))
            {
                await stop.CancelAsync();
            }
        });

        model.Asked.Count.ShouldBe(1);
    }

    private static async Task<IList<ChatMessage>> AskAsync(LosingStream model, ChatOptions? options = null, int? maxRetries = null)
    {
        var clock = new FakeTimeProvider();
        var sut = new OpenRouterChatClient(model, "openai/gpt-6.3-astra", timeProvider: clock, maxRetries: maxRetries);
        var answer = sut.GetStreamingResponseAsync(_asked, options).ToListAsync().AsTask();
        // The later asks wait a little first.
        while (!answer.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        return (await answer).ToChatResponse().Messages;
    }

    private static Round Lost(params AIContent[] said) => new(said, Breaks: true);
    private static Round Whole(params AIContent[] said) => new(said, Breaks: false);
    private static TextContent Said(string words) => new(words);
    private static TextReasoningContent Sealed(string thought) => new(thought) { ProtectedData = "seal" };
    private static Ending Finish(ChatFinishReason reason) => new(reason);

    private sealed record Round(IReadOnlyList<AIContent> Said, bool Breaks);

    private sealed class Ending(ChatFinishReason reason) : AIContent
    {
        public ChatFinishReason Reason => reason;
    }

    private sealed class LosingStream(params Round[] rounds) : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Asked { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Asked.Add([.. messages]);
            var id = $"resp-{Asked.Count}";
            var round = rounds[Asked.Count - 1];
            foreach (var said in round.Said)
            {
                await Task.Yield();
                yield return said is Ending ending
                    ? new ChatResponseUpdate(ChatRole.Assistant, []) { ResponseId = id, FinishReason = ending.Reason }
                    : new ChatResponseUpdate(ChatRole.Assistant, [said]) { ResponseId = id };
            }

            if (round.Breaks)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "OpenAI closed the socket in the middle of an answer.");
            }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}