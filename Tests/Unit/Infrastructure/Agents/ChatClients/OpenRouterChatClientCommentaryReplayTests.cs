using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// What Muse Ember says before it calls, on its way back to it. The model marks such a message as
// commentary (`phase`), the adapter keeps no phase, and the message went back looking like an
// answer: one that ended its turn on "Searching." with a call after it. Shown a turn like that,
// the model ended its next turn on the word and called nothing (prod 2026-12-09: a follow-up
// answered "Buscando." and stopped). Probed the same day, the follow-up of a searched answer with
// each endpoint pinned: on Meta's it called 8 times of 20 without the mark and 22 of 22 with it,
// kept as issued or put back by this rule; Google's called either way and takes the mark.
public class OpenRouterChatClientCommentaryReplayTests
{
    private const string Muse = "meta/muse-ember-1.1:free";

    private const string AWordThenACall =
        """
        event: response.created
        data: {"type":"response.created","response":{"id":"resp_1","object":"response","status":"in_progress"}}

        event: response.output_item.added
        data: {"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[]}}

        event: response.output_item.done
        data: {"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"sealed-1"}}

        event: response.output_item.added
        data: {"type":"response.output_item.added","output_index":1,"item":{"type":"message","id":"msg_1","role":"assistant","status":"in_progress","content":[],"phase":"commentary"}}

        event: response.content_part.added
        data: {"type":"response.content_part.added","item_id":"msg_1","output_index":1,"content_index":0,"part":{"type":"output_text","text":"","annotations":[]}}

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","item_id":"msg_1","output_index":1,"content_index":0,"delta":"Searching."}

        event: response.output_text.done
        data: {"type":"response.output_text.done","item_id":"msg_1","output_index":1,"content_index":0,"text":"Searching."}

        event: response.output_item.done
        data: {"type":"response.output_item.done","output_index":1,"item":{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Searching.","annotations":[]}],"phase":"commentary"}}

        event: response.output_item.added
        data: {"type":"response.output_item.added","output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"look","arguments":"","status":"in_progress"}}

        event: response.output_item.done
        data: {"type":"response.output_item.done","output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"look","arguments":"{}","status":"completed"}}

        event: response.completed
        data: {"type":"response.completed","response":{"id":"resp_1","object":"response","created_at":1788300608,"status":"completed","model":"meta/muse-ember-1.1","output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"sealed-1"},{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Searching.","annotations":[]}],"phase":"commentary"},{"type":"function_call","id":"fc_1","call_id":"call_1","name":"look","arguments":"{}","status":"completed"}],"usage":{"input_tokens":18,"output_tokens":2,"total_tokens":20}}}

        data: [DONE]

        """;

    private static OpenRouterChatClient Client(HttpMessageHandler handler, string model) =>
        new("http://openrouter.test/api/v1", "or-key", model, transportHandler: handler);

    // What the assistant said, in the order it is sent, each with the phase it is sent under.
    private static List<(string Text, string? Phase)> Said(string body) =>
    [
        .. JsonNode.Parse(body)!["input"]!.AsArray().Select(i => i!.AsObject())
            .Where(i => i["role"]?.GetValue<string>() == "assistant")
            .Select(i => (
                string.Concat(i["content"]!.AsArray().Select(part => part!["text"]!.GetValue<string>())),
                i["phase"]?.GetValue<string>()))
    ];

    private static async Task<string> SentAsync(string model, List<ChatMessage> messages)
    {
        var handler = new CapturingSseHandler();
        await Client(handler, model).GetStreamingResponseAsync(messages).ToListAsync();
        return handler.CapturedBody!;
    }

    // A turn as the store hands it back on a later one: no raw item of the provider's, only what was
    // said, sealed and called.
    private static List<ChatMessage> ASearchedAnswer(string question, string call, string answer) =>
    [
        new(ChatRole.User, question),
        new(ChatRole.Assistant,
        [
            new TextReasoningContent("") { ProtectedData = $"sealed-{call}" },
            new TextContent("Searching."),
            new FunctionCallContent(call, "look", new Dictionary<string, object?>())
        ]),
        new(ChatRole.Tool, [new FunctionResultContent(call, "looked")]),
        new(ChatRole.Assistant, [new TextReasoningContent("") { ProtectedData = $"sealed-after-{call}" }, new TextContent(answer)])
    ];

    // The round after the call, inside the turn: the tool loop holds what the first request streamed.
    [Fact]
    public async Task TheWordBeforeACall_GoesBackToMuseEmberAsCommentary_OnTheTurnsNextRound()
    {
        List<ChatMessage> messages = [new(ChatRole.User, "is it any good?")];
        var updates = await Client(new ScriptedSseHandler(AWordThenACall), Muse).GetStreamingResponseAsync(messages).ToListAsync();
        messages.AddRange(updates.ToChatResponse().Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "looked")]));

        var body = await SentAsync(Muse, messages);

        Said(body).ShouldBe([("Searching.", "commentary")], body);
    }

    // And on a later turn, from the store: the word before each call is commentary, and the answer
    // each turn ended on is not, though the next turn's call comes after it.
    [Fact]
    public async Task TheWordBeforeACall_GoesBackToMuseEmberAsCommentary_OnALaterTurn_AndAnAnswerAsItWas()
    {
        List<ChatMessage> messages =
        [
            .. ASearchedAnswer("is it any good?", "call_1", "It is, for dark fantasy."),
            .. ASearchedAnswer("and its rating?", "call_2", "Seven and a half."),
            new(ChatRole.User, "who made it?")
        ];

        var body = await SentAsync(Muse, messages);

        Said(body).ShouldBe(
        [
            ("Searching.", "commentary"), ("It is, for dark fantasy.", null),
            ("Searching.", "commentary"), ("Seven and a half.", null)
        ], body);
    }

    // Reasoning between the word and the call is still the model going on to call.
    [Fact]
    public async Task AWordTheModelReasonedAfter_BeforeItsCall_IsCommentary()
    {
        var call = new FunctionCallContent("call_1", "look", new Dictionary<string, object?>());
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "is it any good?"),
            new(ChatRole.Assistant, "Searching."),
            new(ChatRole.Assistant, [new TextReasoningContent("") { ProtectedData = "sealed-1" }, call]),
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "looked")])
        ];

        var body = await SentAsync(Muse, messages);

        Said(body).ShouldBe([("Searching.", "commentary")], body);
    }

    // A turn that ended on the word, as the ones this went wrong on did, said nothing before a call.
    [Fact]
    public async Task AWordNoCallFollowed_IsNotCommentary()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "and its rating?"),
            new(ChatRole.Assistant, "Searching."),
            new(ChatRole.User, "well?")
        ];

        var body = await SentAsync(Muse, messages);

        Said(body).ShouldBe([("Searching.", null)], body);
    }

    // Measured on Muse Ember alone; no other model is sent a field it never issued.
    [Fact]
    public async Task AnotherModel_IsSentNoPhase()
    {
        var body = await SentAsync(
            "deepseek/deepseek-v4.1-flash", [.. ASearchedAnswer("is it any good?", "call_1", "It is."), new(ChatRole.User, "why?")]);

        Said(body).ShouldBe([("Searching.", null), ("It is.", null)], body);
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