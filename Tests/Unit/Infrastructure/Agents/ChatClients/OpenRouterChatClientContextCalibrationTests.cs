using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Text;
using Domain.DTOs.Metrics;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// The estimate that decides what is cut is characters over four, and no model bills that: on prod
// (2026-12-07) Claude counted 1,004,256 tokens where the estimate stood under 760,000 and the turn
// was refused, while DeepSeek counted 470,483 for an estimated 757,916. What the provider says a
// request weighed corrects the next one, and a request it refuses as too long is cut and sent again.
// On the real pipeline, because the refusal's wording is read off the SDK's exception.
public sealed class OpenRouterChatClientContextCalibrationTests
{
    private const string Oldest = "oldest-exchange";
    private const string Asked = "what-was-asked";

    private readonly RecordingMetricsPublisher _metrics = new();

    [Fact]
    public async Task AModelThatCountsMoreThanTheEstimate_IsCutSoonerOnItsNextRequest()
    {
        var handler = new ScriptedHandler((_, _) => Served(inputTokens: 2000));
        using var client = Client(handler, window: 1000);

        await client.GetResponseAsync(History(exchanges: 3));
        _metrics.Published.OfType<ContextTruncationEvent>().ShouldBeEmpty();

        await client.GetResponseAsync(History(exchanges: 3));

        _metrics.Published.OfType<ContextTruncationEvent>().ShouldHaveSingleItem();
        handler.Bodies[1].ShouldNotContain(Oldest);
        handler.Bodies[1].ShouldContain(Asked);
    }

    [Fact]
    public async Task AModelThatCountsLessThanTheEstimate_KeepsWhatFitsOnItsNextRequest()
    {
        var handler = new ScriptedHandler((_, _) => Served(inputTokens: 300));
        using var client = Client(handler, window: 1000);

        await client.GetResponseAsync(History(exchanges: 7));
        _metrics.Published.OfType<ContextTruncationEvent>().ShouldHaveSingleItem();
        handler.Bodies[0].ShouldNotContain(Oldest);

        await client.GetResponseAsync(History(exchanges: 7));

        _metrics.Published.OfType<ContextTruncationEvent>().ShouldHaveSingleItem();
        handler.Bodies[1].ShouldContain(Oldest);
    }

    // On prod (2026-12-12) one tool result held most of a conversation's tokens and was denser than the
    // rest: the count of a request it had been cut from made the whole look small enough, so every
    // other request went out with it, at 950,000 tokens against a cut meant to be made at 760,000.
    [Fact]
    public async Task WhatWasCutForWhatTheModelCounted_StaysCutWhenTheRestCountsForLess()
    {
        var handler = new ScriptedHandler((_, body) => Served(inputTokens: body.Contains(Oldest) ? 2000 : 300));
        using var client = Client(handler, window: 1000);

        foreach (var _ in Enumerable.Range(0, 4))
        {
            await client.GetResponseAsync(History(exchanges: 3));
        }

        handler.Bodies.Select(body => body.Contains(Oldest)).ShouldBe([true, false, false, false]);
    }

    // One model's count says nothing of another's: a turn switched to another model starts from the estimate.
    [Fact]
    public async Task WhatOneModelCounted_IsNotHeldAgainstAnother()
    {
        var handler = new ScriptedHandler((_, _) => Served(inputTokens: 2000));
        using var client = Client(handler, window: 1000);

        await client.GetResponseAsync(History(exchanges: 3));
        await client.GetResponseAsync(History(exchanges: 3), new ChatOptions { ModelId = "another/model" });

        _metrics.Published.OfType<ContextTruncationEvent>().ShouldBeEmpty();
    }

    // Meta counts the output it keeps room for into the window, so what is left for the input is less.
    [Theory]
    [InlineData("prompt is too long: 1200 tokens > 1000 maximum")]
    [InlineData("The input (1200 tokens) plus the requested output (200 tokens) exceeds the model's context window of "
        + "1200 tokens. Reduce the input or the maximum output tokens.")]
    public async Task ARequestRefusedAsTooLong_IsCutToWhatTheProviderCountedAndSentAgain(string refusal)
    {
        var handler = new ScriptedHandler((attempt, _) => attempt == 1
            ? TooLong(refusal)
            : Served(inputTokens: 500));
        using var client = Client(handler, window: 100_000);

        var response = await client.GetResponseAsync(History(exchanges: 3));

        response.Text.ShouldBe("ok");
        handler.Bodies.Count.ShouldBe(2);
        handler.Bodies[0].ShouldContain(Oldest);
        handler.Bodies[1].ShouldNotContain(Oldest);
        handler.Bodies[1].ShouldContain(Asked);
        _metrics.Published.OfType<ContextTruncationEvent>().ShouldHaveSingleItem().MaxContextTokens.ShouldBe(1000);
    }

    [Fact]
    public async Task WhatARefusalCut_StaysCutOnTheNextRequest()
    {
        var handler = new ScriptedHandler((_, body) => body.Contains(Oldest)
            ? TooLong("prompt is too long: 2000 tokens > 1000 maximum")
            : Served(inputTokens: 100));
        using var client = Client(handler, window: 1000);

        await client.GetResponseAsync(History(exchanges: 3));
        await client.GetResponseAsync(History(exchanges: 3));

        handler.Bodies.Select(body => body.Contains(Oldest)).ShouldBe([true, false, false]);
    }

    [Fact]
    public async Task ARequestRefusedAsTooLong_WithNothingLeftToCut_FailsAsItDid()
    {
        var handler = new ScriptedHandler((_, _) => TooLong("prompt is too long: 1200 tokens > 1000 maximum"));
        using var client = Client(handler, window: 100_000);

        var ex = await Should.ThrowAsync<ClientResultException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, Asked)]));

        ex.Status.ShouldBe(400);
        handler.Bodies.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARequestRefusedForAnotherReason_IsNotSentAgain()
    {
        var handler = new ScriptedHandler((_, _) => TooLong("tools.3.custom.input_schema: unsupported keyword"));
        using var client = Client(handler, window: 100_000);

        await Should.ThrowAsync<ClientResultException>(() => client.GetResponseAsync(History(exchanges: 3)));

        handler.Bodies.Count.ShouldBe(1);
    }

    private OpenRouterChatClient Client(HttpMessageHandler handler, int window) =>
        new("http://localhost/api/v1", "test-key", "configured/model",
            maxContextTokens: window, metricsPublisher: _metrics, transportHandler: handler);

    // Each exchange estimates at a little over 200 tokens, the first carrying a word to look for.
    private static List<ChatMessage> History(int exchanges) =>
    [
        .. Enumerable.Range(0, exchanges).SelectMany(i => new[]
        {
            new ChatMessage(ChatRole.User, (i == 0 ? Oldest : "said") + new string('a', 400)),
            new ChatMessage(ChatRole.Assistant, new string('b', 400))
        }),
        new ChatMessage(ChatRole.User, Asked)
    ];

    private static HttpResponseMessage Served(int inputTokens) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """
              event: response.created
              data: {"type":"response.created","response":{"id":"resp_1","object":"response","status":"in_progress"}}

              event: response.output_item.added
              data: {"type":"response.output_item.added","item":{"content":[],"id":"msg_1","role":"assistant","status":"in_progress","type":"message"}}

              event: response.output_text.delta
              data: {"type":"response.output_text.delta","item_id":"msg_1","delta":"ok"}

              event: response.output_item.done
              data: {"type":"response.output_item.done","item":{"type":"message","status":"completed","id":"msg_1","content":[{"type":"output_text","annotations":[],"logprobs":[],"text":"ok"}],"role":"assistant"}}

              event: response.completed
              data: {"type":"response.completed","response":{"id":"resp_1","object":"response","status":"completed","model":"test-model","output":[{"type":"message","status":"completed","id":"msg_1","content":[{"type":"output_text","annotations":[],"logprobs":[],"text":"ok"}],"role":"assistant"}],"usage":{"input_tokens":INPUT,"output_tokens":1,"total_tokens":INPUT}}}

              data: [DONE]


              """.Replace("INPUT", inputTokens.ToString(CultureInfo.InvariantCulture)),
            Encoding.UTF8, "text/event-stream")
    };

    private static HttpResponseMessage TooLong(string message) => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent(
            $$$"""{"error":{"message":"{{{message}}}","code":400}}""", Encoding.UTF8, "application/json")
    };

    private sealed class ScriptedHandler(Func<int, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return answer(Bodies.Count, Bodies[^1]);
        }
    }
}