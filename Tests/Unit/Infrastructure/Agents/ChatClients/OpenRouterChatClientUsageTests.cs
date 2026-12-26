using System.Net;
using System.Text;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// The deployment's metrics were told what each request read and wrote, by person and model; nothing
// said what one conversation had cost, or how much of it its model was reading. Every request is now
// counted under the conversation that pays for it as it answers, on the provider's own figures, and a
// round of the conversation's own turn says what the conversation reads as from there.
public class OpenRouterChatClientUsageTests
{
    private const string Astra = "openai/gpt-6.3-astra";
    private static readonly AgentKey _conversation = new("7:1", "jonas");

    // Long enough to be a handoff (OpenRouterChatClientCompactionTests).
    private static readonly string _summary = "SUMMARY: one render done, the outline is still thin. " + new string('s', 400);

    private readonly Counts _counts = new();
    private readonly Summaries _summaries = new();

    [Fact]
    public async Task ARequest_IsCountedUnderItsConversation_WithWhatTheConversationReadsAsNow()
    {
        var client = Client(new Wire(Said("ok", input: 1_200, output: 80, cached: 900)), window: 1_000_000, compactAt: 500_000);

        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], Options()).ToListAsync();

        _counts.Requests.ShouldHaveSingleItem().ShouldBe(
            (_conversation.ToString(), new RequestUsage(1_200, 80, 900, new ContextSize(1_280, 500_000, 1_000_000))));
    }

    // A provider that says nothing of caching has not said that nothing was cached.
    [Fact]
    public async Task ARequestWhoseProviderSaysNothingOfCaching_IsCountedWithNone()
    {
        var client = Client(new Wire(Said("ok", input: 1_200, output: 80)));

        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], Options()).ToListAsync();

        _counts.Requests.ShouldHaveSingleItem().Usage.ShouldBe(new RequestUsage(1_200, 80, null, new ContextSize(1_280, null, null)));
    }

    // A worker's run is no part of what its conversation's model reads, and is paid for all the same.
    [Fact]
    public async Task AWorkersRequest_IsCountedUnderTheConversationThatRanIt_AndSaysNothingOfItsContext()
    {
        var run = new WorkerRunKey(_conversation, "0a1b2c3d").ToString();
        var client = Client(new Wire(Said("found", input: 400, output: 30, cached: 100)), history: run);

        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "find it")], Options()).ToListAsync();

        _counts.Requests.ShouldHaveSingleItem().ShouldBe((_conversation.ToString(), new RequestUsage(400, 30, 100)));
    }

    // The request a summary is asked of is paid for like any other and is not a round of the turn: the
    // one sent after it, through the summary, is what says how little the conversation reads as now.
    [Fact]
    public async Task ASummaryWrittenMidTurn_IsPaidForByTheConversation_AndTheRoundAfterItSaysWhatItReadsAs()
    {
        var wire = new Wire(Said(_summary, input: 5_000, output: 300, cached: 4_000), Said("ok", input: 700, output: 10, cached: 0));

        await Client(wire, compactAt: 500).GetStreamingResponseAsync(AWorkedTurn(), Options()).ToListAsync();

        _counts.Requests.Select(counted => counted.Usage).ShouldBe(
        [
            new RequestUsage(5_000, 300, 4_000),
            new RequestUsage(700, 10, 0, new ContextSize(710, 500, null))
        ]);
        _counts.ReadAs.ShouldBeEmpty();
    }

    // No request follows a summary the person asked for: the conversation is said to read as the
    // summary left it, or its page would go on showing the size it was summarised to be rid of.
    [Fact]
    public async Task AConversationSummarisedWhenAskedToBe_ReadsAsItsSummaryLeftIt()
    {
        List<ChatMessage> messages = [.. AWorkedTurn(), new(ChatRole.Assistant, "Done."), ASummaryAsk("ask-1")];

        await Client(new Wire(Said(_summary, input: 5_000, output: 300))).GetStreamingResponseAsync(messages, Options()).ToListAsync();

        _counts.Requests.ShouldHaveSingleItem().ShouldBe((_conversation.ToString(), new RequestUsage(5_000, 300, null)));
        var (history, readsAs) = _counts.ReadAs.ShouldHaveSingleItem();
        history.ShouldBe(_conversation.ToString());
        readsAs.Tokens.ShouldBeInRange(1, 1_999);
    }

    // A reply nothing was said of costs nothing anybody knows.
    [Fact]
    public async Task ARequestWhoseReplySaysNoUsage_IsNotCounted()
    {
        var client = Client(new Wire(Said("ok", input: null, output: null)));

        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], Options()).ToListAsync();

        _counts.Requests.ShouldBeEmpty();
    }

    // The factory hands a history-keeping agent's client where its requests are counted, whichever
    // host answers the turn: a box's are its conversation's as OpenRouter's are.
    [Theory]
    [InlineData("z-ai/glm-5.2")]
    [InlineData("lemonade/small")]
    public async Task AClientBuiltForAKeptHistory_CountsItsRequests_WhicheverHostAnswers(string model)
    {
        var models = new FixedLemonadeModelSource([new LemonadeModel("small", [], 5_000)]);
        var services = new Mock<IServiceProvider>();
        services.Setup(sp => sp.GetService(typeof(IConversationUsages))).Returns(_counts);
        var factory = new MultiAgentFactory(
            services.Object,
            Mock.Of<IAgentDefinitionProvider>(),
            new OpenRouterConfig { ApiUrl = "http://openrouter.test/api/v1", ApiKey = "key" },
            Mock.Of<IDomainToolRegistry>());
        using var client = factory.CreateChatClient(
            "configured/model", new RecordingMetricsPublisher(), 1_000,
            transportHandler: new LemonadeResponsesSseHandler(), lemonadeTransportHandler: new LemonadeResponsesSseHandler(),
            lemonade: new LemonadeHost(new LemonadeChatHostOptions { ApiUrl = "http://box.test:13305/api/v1" }, models),
            history: _conversation.ToString());

        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = model }).ToListAsync();

        _counts.Requests.ShouldHaveSingleItem().ShouldBe(
            (_conversation.ToString(), new RequestUsage(18, 2, 0, new ContextSize(20, null, 1_000))));
    }

    // A conversation moved to a model that holds less than the rest is cut at that model's size, or the model refuses
    // it whole; a larger one of its own never widens what the deployment sends.
    [Theory]
    [InlineData("x-ai/grok", 500)]
    [InlineData("a/model-with-room", 1_000)]
    [InlineData("a/model-nobody-configured", 1_000)]
    public async Task AClientsWindow_IsTheModelsOwnWhereItIsTheSmaller(string model, int window)
    {
        var services = new Mock<IServiceProvider>();
        services.Setup(sp => sp.GetService(typeof(IConversationUsages))).Returns(_counts);
        var factory = new MultiAgentFactory(
            services.Object,
            Mock.Of<IAgentDefinitionProvider>(),
            new OpenRouterConfig
            {
                ApiUrl = "http://openrouter.test/api/v1", ApiKey = "key", MaxContextTokens = 1_000,
                ModelContextTokens = new Dictionary<string, int> { ["x-ai/grok"] = 500, ["a/model-with-room"] = 2_000 }
            },
            Mock.Of<IDomainToolRegistry>());
        using var client = factory.CreateChatClient(
            "configured/model", new RecordingMetricsPublisher(), transportHandler: new LemonadeResponsesSseHandler(),
            history: _conversation.ToString());

        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = model }).ToListAsync();

        _counts.Requests.ShouldHaveSingleItem().Usage.Context.ShouldBe(new ContextSize(20, null, window));
    }

    private OpenRouterChatClient Client(Wire wire, int? window = null, int? compactAt = null, string? history = null) =>
        new("http://openrouter.test/api/v1", "or-key", Astra, maxContextTokens: window, transportHandler: wire,
            summaries: new ConversationSummaries(_summaries, history ?? _conversation.ToString(), _ => compactAt),
            counted: ConversationCount.Of(_counts, history ?? _conversation.ToString()));

    private static ChatOptions Options() => new()
    {
        Tools = [AIFunctionFactory.Create(() => "looked", "look", "Looks.")],
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [ConversationContextMeta.OptionsKey] = new ConversationContext(
                _conversation.AgentId!, _conversation.ConversationId, "Dethon", new ReplyTarget("signalr", _conversation.ConversationId))
        }
    };

    // A turn at work past a round of tools whose answer weighs some 2,000 tokens.
    private static List<ChatMessage> AWorkedTurn()
    {
        var asked = new ChatMessage(ChatRole.User, "make the animation as good as you can");
        asked.SetEntryId("turn-1");
        return
        [
            new(ChatRole.User, "hello"),
            new(ChatRole.Assistant, "Hello!"),
            asked,
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "look")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 8_000))])
        ];
    }

    private static ChatMessage ASummaryAsk(string entryId)
    {
        var ask = new ChatMessage(ChatRole.User, "/compact");
        ask.MarkCompaction();
        ask.SetEntryId(entryId);
        return ask;
    }

    private static string Said(string text, int? input, int? output, int? cached = null)
    {
        var details = cached is null ? "" : $$""","input_tokens_details":{"cached_tokens":{{cached}}}""";
        var usage = input is null
            ? ""
            : $$""","usage":{"input_tokens":{{input}},"output_tokens":{{output}},"total_tokens":{{input + output}}{{details}}}""";
        return $$$"""
            data: {"type":"response.created","response":{"id":"gen-1","object":"response","status":"in_progress","output":[]}}

            data: {"type":"response.output_item.added","output_index":0,"item":{"id":"msg_1","type":"message","status":"in_progress","role":"assistant","content":[]}}

            data: {"type":"response.content_part.added","output_index":0,"item_id":"msg_1","content_index":0,"part":{"type":"output_text","text":"","annotations":[],"logprobs":[]}}

            data: {"type":"response.output_text.delta","output_index":0,"item_id":"msg_1","content_index":0,"delta":"{{{text}}}"}

            data: {"type":"response.output_text.done","output_index":0,"item_id":"msg_1","content_index":0,"text":"{{{text}}}","logprobs":[]}

            data: {"type":"response.output_item.done","output_index":0,"item":{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"{{{text}}}","annotations":[],"logprobs":[]}]}}

            data: {"type":"response.completed","response":{"id":"gen-1","object":"response","created_at":1797216165,"status":"completed","model":"openai/gpt-6.3-astra","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"{{{text}}}","annotations":[],"logprobs":[]}]}]{{{usage}}}}}

            data: [DONE]


            """;
    }

    // Each request answered with the next of the event streams it was given; the last answers any after it.
    private sealed class Wire(params string[] answers) : HttpMessageHandler
    {
        private int _asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    answers[Math.Min(Interlocked.Increment(ref _asked), answers.Length) - 1], Encoding.UTF8, "text/event-stream")
            });
    }

    private sealed class Counts : IConversationUsages
    {
        public List<(string History, RequestUsage Usage)> Requests { get; } = [];

        public List<(string History, ContextSize Context)> ReadAs { get; } = [];

        public Task CountAsync(string history, RequestUsage request, CancellationToken ct)
        {
            Requests.Add((history, request));
            return Task.CompletedTask;
        }

        public Task ReadsAsAsync(string history, ContextSize context, CancellationToken ct)
        {
            ReadAs.Add((history, context));
            return Task.CompletedTask;
        }
    }

    private sealed class Summaries : IConversationCompactions
    {
        private readonly Dictionary<string, ConversationCompaction> _byHistory = [];

        public Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct) =>
            Task.FromResult(_byHistory.GetValueOrDefault(history));

        public Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct)
        {
            _byHistory[history] = compaction;
            return Task.CompletedTask;
        }
    }
}