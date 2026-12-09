using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// Reasoning on its way back to the model that wrote it. Muse Ember seals its reasoning and streams
// no summary of it, and the adapter replays the item with a summary part all the same, an empty
// one. The Google endpoint refuses any summary part beside the sealed copy, so a turn that called
// a tool failed on its very next request (HTTP 400, "Reasoning input must contain only
// encrypted_content.", prod 2026-12-09). Probed the same day with each endpoint pinned: Google
// refuses the part empty or worded and Meta takes both; both take the sealed copy under an empty
// summary, and a call with no reasoning in front of it.
public class OpenRouterChatClientReasoningReplayTests
{
    private const string Muse = "meta/muse-ember-1.1:free";

    private const string ReasonedCall =
        """
        event: response.created
        data: {"type":"response.created","response":{"id":"resp_1","object":"response","status":"in_progress"}}

        event: response.output_item.added
        data: {"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[]}}

        event: response.output_item.done
        data: {"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"sealed-1"}}

        event: response.output_item.added
        data: {"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"look","arguments":"","status":"in_progress"}}

        event: response.output_item.done
        data: {"type":"response.output_item.done","output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"look","arguments":"{}","status":"completed"}}

        event: response.completed
        data: {"type":"response.completed","response":{"id":"resp_1","object":"response","created_at":1788300608,"status":"completed","model":"meta/muse-ember-1.1","output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"sealed-1"},{"type":"function_call","id":"fc_1","call_id":"call_1","name":"look","arguments":"{}","status":"completed"}],"usage":{"input_tokens":18,"output_tokens":2,"total_tokens":20}}}

        data: [DONE]

        """;

    private static OpenRouterChatClient Client(HttpMessageHandler handler, string model) =>
        new("http://openrouter.test/api/v1", "or-key", model, transportHandler: handler);

    private static List<JsonObject> ReasoningSent(string body) =>
        [.. JsonNode.Parse(body)!["input"]!.AsArray().Select(i => i!.AsObject()).Where(i => i["type"]?.GetValue<string>() == "reasoning")];

    // The turn as the tool loop holds it: what the first request streamed, then the tool's answer.
    private static async Task<List<ChatMessage>> AfterAReasonedCallAsync(string model)
    {
        var first = new ScriptedSseHandler(ReasonedCall);
        List<ChatMessage> messages = [new(ChatRole.User, "take a look at the app")];
        var updates = await Client(first, model).GetStreamingResponseAsync(messages).ToListAsync();
        messages.AddRange(updates.ToChatResponse().Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "looked")]));
        return messages;
    }

    [Fact]
    public async Task MuseEmbersOwnReasoning_GoesBackAsItsSealedCopyAlone()
    {
        var messages = await AfterAReasonedCallAsync(Muse);
        var handler = new CapturingSseHandler();

        await Client(handler, Muse).GetStreamingResponseAsync(messages).ToListAsync();

        var reasoning = ReasoningSent(handler.CapturedBody!).ShouldHaveSingleItem(handler.CapturedBody);
        reasoning["encrypted_content"]!.GetValue<string>().ShouldBe("sealed-1");
        reasoning["id"]!.GetValue<string>().ShouldBe("rs_1");
        reasoning["summary"]!.AsArray().ShouldBeEmpty();
        reasoning.ContainsKey("content").ShouldBeFalse();
    }

    // The model is chosen a turn at a time, so a thread holds reasoning other models wrote: readable
    // text with nothing sealed, which is no reasoning Muse Ember can be handed back.
    [Fact]
    public async Task ReasoningWithNoSealedCopy_IsNotSentToMuseEmber()
    {
        var foreign = new TextReasoningContent("The AC is in the office.")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoningItemId"] = "rs_tmp_kgh82nx5128" }
        };
        var call = new FunctionCallContent("call_1", "look", new Dictionary<string, object?>());
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "take a look at the app"),
            new(ChatRole.Assistant, [foreign, call]),
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "looked")])
        ];
        var handler = new CapturingSseHandler();

        await Client(handler, Muse).GetStreamingResponseAsync(messages).ToListAsync();

        ReasoningSent(handler.CapturedBody!).ShouldBeEmpty(handler.CapturedBody);
        handler.CapturedBody!.ShouldContain("\"call_1\"");
    }

    // Every other model's reasoning goes back as the adapter wrote it: DeepSeek's own host refuses
    // a call whose reasoning text was taken away.
    [Fact]
    public async Task AnotherModelsReasoning_KeepsTheAdaptersShape()
    {
        const string model = "deepseek/deepseek-v4.1-flash";
        var messages = await AfterAReasonedCallAsync(model);
        var handler = new CapturingSseHandler();

        await Client(handler, model).GetStreamingResponseAsync(messages).ToListAsync();

        var reasoning = ReasoningSent(handler.CapturedBody!).ShouldHaveSingleItem(handler.CapturedBody);
        reasoning["encrypted_content"]!.GetValue<string>().ShouldBe("sealed-1");
        reasoning["summary"]!.AsArray().ShouldHaveSingleItem();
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