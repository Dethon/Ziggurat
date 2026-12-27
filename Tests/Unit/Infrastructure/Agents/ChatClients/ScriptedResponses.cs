using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// Answers each request with the next script of events, and loses the line at the end of a script that says so,
// as a socket closed under an answer does, or says no more and keeps it open.
internal sealed class ScriptedResponses(params ScriptedResponses.Script[] scripts) : HttpMessageHandler
{
    internal enum End { Whole, Lost, Silent }

    internal sealed record Script(string Events, End End);

    public List<JsonObject> Asked { get; } = [];

    public static Script Whole(params string[] events) => new(Written(events), End.Whole);

    public static Script Lost(params string[] events) => new(Written(events), End.Lost);

    public static Script Silent(params string[] events) => new(Written(events), End.Silent);

    public static string Word(string text) =>
        $$$$"""{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":"{{{{text}}}}"}""";

    public static string Thinking(string id, string text) =>
        $$$$"""{"type":"response.reasoning_summary_text.delta","item_id":"{{{{id}}}}","output_index":0,"summary_index":0,"delta":"{{{{text}}}}"}""";

    public static string Thought(string id, string seal) =>
        $$$$"""{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"{{{{id}}}}","summary":[],"encrypted_content":"{{{{seal}}}}"}}""";

    public static string Call(string id, string name) =>
        $$$$"""{"type":"response.output_item.done","output_index":1,"item":{"type":"function_call","id":"fc_{{{{id}}}}","call_id":"{{{{id}}}}","name":"{{{{name}}}}","arguments":"{}","status":"completed"}}""";

    public static string Completed() => Ended("response.completed", "\"status\":\"completed\"");

    public static string CutShort() =>
        Ended("response.incomplete", "\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}");

    // How a provider says under a 200 that it could not answer: an event of its own, or the response's end.
    public static string Failed(string code, string message) =>
        $$$$"""{"type":"error","sequence_number":1,"code":"{{{{code}}}}","message":"{{{{message}}}}","param":null}""";

    public static string FailedResponse(string code, string message) =>
        $$$$"""{"type":"response.failed","response":{"id":"resp_1","object":"response","created_at":1788300608,"status":"failed","model":"m","output":[],"error":{"code":"{{{{code}}}}","message":"{{{{message}}}}"}}}""";

    private static string Ended(string type, string status) =>
        $$$$"""{"type":"{{{{type}}}}","response":{"id":"resp_1","object":"response","created_at":1788300608,"store":false,{{{{status}}}},"model":"m","output":[],"usage":{"input_tokens":18,"output_tokens":2,"total_tokens":20,"cost":0.5}}}""";

    private static string Written(IEnumerable<string> events) =>
        string.Concat(events.Select(e => $"event: {JsonNode.Parse(e)!["type"]!.GetValue<string>()}\ndata: {e}\n\n"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Asked.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject());
        var script = scripts[Asked.Count - 1];
        var content = new StreamContent(new Line(Encoding.UTF8.GetBytes(script.Events), script.End));
        content.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Line(byte[] said, End end) : MemoryStream(said)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0 && end == End.Silent)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return read > 0 || end != End.Lost
                ? read
                : throw new HttpIOException(HttpRequestError.ResponseEnded, "OpenAI closed the socket in the middle of an answer.");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}