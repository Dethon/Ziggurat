using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.Prompts;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// GPT 6.3 Astra's persistent reasoning as OpenRouter takes it (probed 2026-12-14, pinned to OpenAI): no
// fixed effort, a deadline in its place and OpenAI's own clock among the tools. The answer carries items
// the adapter keeps none of, and OpenAI refuses a conversation that has an answer in it and no deadline
// before it, so each request restates one first and renews it last.
public class OpenRouterChatClientPersistentReasoningTests
{
    private const string Astra = "openai/gpt-6.3-astra";

    // As OpenAI streamed it, cut to one of each: the deadline, the time, a look at the clock, a word
    // and a call.
    private const string ATimedWordThenACall =
        """
        data: {"type":"response.created","response":{"id":"gen-1","object":"response","status":"in_progress","output":[]}}

        data: {"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-15T02:42:45.889773629Z","reason":"activated"}}

        data: {"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-15T02:42:45.889773629Z","reason":"activated"}}

        data: {"type":"response.output_item.added","output_index":1,"item":{"type":"current_time_reminder","id":"ctr_1","current_time":"2026-12-14T02:42:46.091827951Z"}}

        data: {"type":"response.output_item.done","output_index":1,"item":{"type":"current_time_reminder","id":"ctr_1","current_time":"2026-12-14T02:42:46.091827951Z"}}

        data: {"type":"response.output_item.added","output_index":2,"item":{"type":"clock_call","id":"cc_1","call_id":"call_clock"}}

        data: {"type":"response.output_item.done","output_index":2,"item":{"type":"clock_call","id":"cc_1","call_id":"call_clock"}}

        data: {"type":"response.output_item.added","output_index":3,"item":{"type":"clock_call_output","id":"cco_1","call_id":"call_clock","output":"2026-12-14T02:42:46.817560143Z"}}

        data: {"type":"response.output_item.done","output_index":3,"item":{"type":"clock_call_output","id":"cco_1","call_id":"call_clock","output":"2026-12-14T02:42:46.817560143Z"}}

        data: {"type":"response.output_item.added","output_index":4,"item":{"id":"msg_1","type":"message","status":"in_progress","role":"assistant","content":[],"phase":"commentary"}}

        data: {"type":"response.content_part.added","output_index":4,"item_id":"msg_1","content_index":0,"part":{"type":"output_text","text":"","annotations":[],"logprobs":[]}}

        data: {"type":"response.output_text.delta","output_index":4,"item_id":"msg_1","content_index":0,"delta":"It is 02:42."}

        data: {"type":"response.output_text.done","output_index":4,"item_id":"msg_1","content_index":0,"text":"It is 02:42.","logprobs":[]}

        data: {"type":"response.output_item.done","output_index":4,"item":{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"It is 02:42.","annotations":[],"logprobs":[]}],"phase":"commentary"}}

        data: {"type":"response.output_item.added","output_index":5,"item":{"id":"rs_1","type":"reasoning","status":"in_progress","summary":[]}}

        data: {"type":"response.output_item.done","output_index":5,"item":{"id":"rs_1","type":"reasoning","status":"completed","summary":[],"encrypted_content":"sealed-1"}}

        data: {"type":"response.output_item.added","output_index":6,"item":{"id":"fc_1","type":"function_call","status":"in_progress","call_id":"call_1","name":"look","arguments":""}}

        data: {"type":"response.function_call_arguments.done","output_index":6,"item_id":"fc_1","name":"look","arguments":"{}"}

        data: {"type":"response.output_item.done","output_index":6,"item":{"id":"fc_1","type":"function_call","status":"completed","call_id":"call_1","name":"look","arguments":"{}"}}

        data: {"type":"response.completed","response":{"id":"gen-1","object":"response","created_at":1797216165,"status":"completed","model":"openai/gpt-6.3-astra","output":[{"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-15T02:42:45.889773629Z","reason":"activated"},{"type":"current_time_reminder","id":"ctr_1","current_time":"2026-12-14T02:42:46.091827951Z"},{"type":"clock_call","id":"cc_1","call_id":"call_clock"},{"type":"clock_call_output","id":"cco_1","call_id":"call_clock","output":"2026-12-14T02:42:46.817560143Z"},{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"It is 02:42.","annotations":[],"logprobs":[]}],"phase":"commentary"},{"id":"rs_1","type":"reasoning","status":"completed","summary":[],"encrypted_content":"sealed-1"},{"id":"fc_1","type":"function_call","status":"completed","call_id":"call_1","name":"look","arguments":"{}"}],"usage":{"input_tokens":18,"output_tokens":2,"total_tokens":20}}}

        data: [DONE]

        """;

    private static ChatOptions Persistent(string? model = null) => new()
    {
        ModelId = model,
        Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh, Output = ReasoningOutput.Summary },
        Tools = [AIFunctionFactory.Create(() => "looked", "look", "Looks.")],
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [OpenRouterChatClient.ExactReasoningEffortKey] = AgentConfigPatch.PersistentEffort
        }
    };

    private static OpenRouterChatClient Client(HttpMessageHandler handler, string model = Astra) =>
        new("http://openrouter.test/api/v1", "or-key", model, transportHandler: handler,
            modelOwnEfforts: m => m == Astra ? [AgentConfigPatch.PersistentEffort] : []);

    private static async Task<JsonObject> SentAsync(List<ChatMessage> messages, ChatOptions options, string model = Astra)
    {
        var handler = new CapturingSseHandler();
        await Client(handler, model).GetStreamingResponseAsync(messages, options).ToListAsync();
        return JsonNode.Parse(handler.CapturedBody!)!.AsObject();
    }

    private static List<string?> Kinds(JsonNode? items) => [.. items!.AsArray().Select(i => i!["type"]?.GetValue<string>())];

    [Fact]
    public async Task APersistentTurn_AsksForADeadlineAndTheClock_AndNoFixedEffort()
    {
        var body = await SentAsync([new(ChatRole.User, "take your time")], Persistent());

        var reasoning = body["reasoning"]!.AsObject();
        reasoning["experimental"]!["persistent"]!["deadline"]!.GetValue<string>().ShouldBe("24h");
        reasoning.ContainsKey("effort").ShouldBeFalse(body.ToJsonString());
        reasoning["summary"]!.GetValue<string>().ShouldBe("concise");
        Kinds(body["tools"]).ShouldBe(["function", "clock"]);
    }

    // A deadline stands before the first thing the model said, or OpenAI refuses the request for having
    // an answer and none; it need not be the one issued, and a renewal as the last item makes the one
    // that counts a day from now. Both the same on every request, so the prompt cached before them holds.
    [Fact]
    public async Task EveryPersistentRequest_RestatesADeadlineFirst_AndRenewsItLast()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello!"), new(ChatRole.User, "now take your time")
        ];

        var first = await SentAsync([new(ChatRole.User, "take your time")], Persistent());
        var later = await SentAsync(messages, Persistent());

        Kinds(first["input"]).ShouldBe(["reasoning_deadline", "message", "message", "configuration_update"]);
        Kinds(later["input"]).ShouldBe(["reasoning_deadline", "message", "message", "message", "message", "configuration_update"]);
        later["input"]![0]!.ToJsonString().ShouldBe(first["input"]![0]!.ToJsonString());
        later["input"]!.AsArray()[^1]!["reasoning"]!["experimental"]!["persistent"]!["deadline"]!.GetValue<string>().ShouldBe("24h");
    }

    // The items OpenAI adds to a persistent answer — its deadline, the time, its looks at the clock —
    // are none the adapter knows, and it hands each on to be sent back as it came. The client keeps the
    // words, the reasoning and the call and none of those: nothing stores them, and a later request at
    // a fixed effort, or one a ChatGPT plan takes, would be refused for carrying them.
    [Fact]
    public async Task APersistentAnswer_IsKeptWithoutItsTimingItems_AndItsNextRoundIsSentWithoutThem()
    {
        List<ChatMessage> messages = [new(ChatRole.User, "what time is it? then look")];
        var updates = await Client(new ScriptedSseHandler(ATimedWordThenACall))
            .GetStreamingResponseAsync(messages, Persistent()).ToListAsync();
        var answer = updates.ToChatResponse();

        answer.Text.ShouldBe("It is 02:42.");
        answer.Messages.SelectMany(m => m.Contents).Select(c => c.GetType().Name)
            .ShouldBe([nameof(TextContent), nameof(TextReasoningContent), nameof(FunctionCallContent)]);

        messages.AddRange(answer.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "looked")]));
        var body = await SentAsync(messages, Persistent());

        Kinds(body["input"]).ShouldBe(
            ["reasoning_deadline", "message", "message", "message", "reasoning", "function_call", "function_call_output", "configuration_update"],
            body.ToJsonString());
    }

    // What the mode asks of a turn is no part of OpenAI's shape: a model works a persistent turn as it
    // would any other unless it is told what the person picked (PersistentTurnNote). Told beside the
    // turn's own message, on every request of the turn, and never to a turn at a fixed effort or a model
    // that does not take the mode, which the two tests below hold by what their requests carry.
    [Fact]
    public async Task APersistentTurn_ReadsTheModeRulesAheadOfItsMessage()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello!"), new(ChatRole.User, "now take your time")
        ];

        var body = await SentAsync(messages, Persistent());

        var said = body["input"]!.AsArray()
            .Where(i => i!["type"]?.GetValue<string>() == "message")
            .Select(i => (Role: i!["role"]!.GetValue<string>(), Text: i["content"]![0]!["text"]!.GetValue<string>()))
            .ToList();
        said.Select(m => m.Role).ShouldBe(["user", "assistant", "user", "user"]);
        said[2].Text.ShouldStartWith(PersistentTurnNote.Lead);
        said[2].Text.ShouldContain(PersistentPrompt.Instructions);
        said[3].Text.ShouldBe("now take your time");
    }

    // Only a model said to take it is asked for it: any other is refused the request by OpenRouter for
    // an effort it does not know, so it is asked for the most it does.
    [Fact]
    public async Task AModelThatDoesNotTakePersistentReasoning_IsAskedForMax()
    {
        var body = await SentAsync([new(ChatRole.User, "take your time")], Persistent("z-ai/glm-5.3"));

        body["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("max");
        body["reasoning"]!.AsObject().ContainsKey("experimental").ShouldBeFalse();
        Kinds(body["tools"]).ShouldBe(["function"]);
        Kinds(body["input"]).ShouldBe(["message"]);
    }

    // A turn at a fixed effort after persistent ones carries none of it: OpenAI refuses a deadline
    // where persistent reasoning is not asked for.
    [Fact]
    public async Task ATurnAtAFixedEffort_CarriesNoDeadline()
    {
        var options = Persistent();
        options.AdditionalProperties = null;

        var body = await SentAsync([new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello!"), new(ChatRole.User, "quick")], options);

        Kinds(body["input"]).ShouldBe(["message", "message", "message"]);
        Kinds(body["tools"]).ShouldBe(["function"]);
    }

    private sealed class ScriptedSseHandler(string sse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
    }
}