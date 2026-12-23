using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tests.Integration.Fixtures;

// OpenAI's Responses API as it answers a ChatGPT plan, over a WebSocket and over HTTP, and OpenRouter's beside
// it, in process: as "WebSocket mode" says it does (2026-12), a socket holds what its last answer read and
// said, and a request that names that answer adds to it. Held is what the model was shown of the request in
// all, whichever way it came.
public sealed class FakeOpenAiSocket : IAsyncDisposable
{
    public sealed record Asked(string By, int Line, string Authorization, string? Session, JsonObject Body, IReadOnlyList<JsonNode> Held, int Bytes)
    {
        public string? After => Body["previous_response_id"]?.GetValue<string>();
        public IReadOnlyList<string> Kinds => [.. Body["input"]!.AsArray().Select(i => i!["type"]!.GetValue<string>())];
    }

    // Items: what the answer is made of. Events: said as they are, in place of an answer. After: what becomes
    // of the socket once it was said. ThinksFor: how long a socket hears no more than that the answer has begun.
    public sealed record Answer(
        IReadOnlyList<JsonObject> Items, IReadOnlyList<string>? Events = null, bool ThenCloses = false, TimeSpan ThinksFor = default);

    private readonly ConcurrentQueue<Asked> _asked = new();
    private WebApplication _app = null!;
    private int _port;
    private int _lines;
    private int _answers;
    private int _open;

    public Uri Root => new($"http://127.0.0.1:{_port}/");
    public IReadOnlyList<Asked> Requests => [.. _asked];
    public int Lines => _lines;
    public int Open => _open;
    public Func<Asked, Answer> Answers { get; set; } = _ => Said("ok");

    // What a socket is refused with as it opens, by the token it was asked with; null opens it.
    public Func<string, HttpStatusCode?> Refuses { get; set; } = _ => null;
    public long? LongestMessage { get; set; }

    // Forgets every answer it holds, as OpenAI may between two requests.
    public bool Forgets { get; set; }

    public static async Task<FakeOpenAiSocket> StartAsync()
    {
        var fake = new FakeOpenAiSocket();
        (fake._port, fake._app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = null;
                options.Listen(IPAddress.Loopback, port);
            });
            var app = builder.Build();
            app.UseWebSockets();
            app.MapGet("/v1/responses", fake.LineAsync);
            app.MapPost("/v1/responses", (HttpContext http, CancellationToken ct) => fake.PostAsync("plan", http, ct));
            app.MapPost("/api/v1/responses", (HttpContext http, CancellationToken ct) => fake.PostAsync("openrouter", http, ct));
            return app;
        });
        return fake;
    }

    public static Answer Said(string text) => new([Message(text)]);

    public static Answer Refused(int status, string code) =>
        new([], [
            new JsonObject
            {
                ["type"] = "error", ["status"] = status,
                ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["code"] = code, ["message"] = "no" }
            }.ToJsonString()
        ]);

    public static JsonObject Message(string text) => new()
    {
        ["type"] = "message", ["id"] = "msg_1", ["status"] = "completed", ["role"] = "assistant", ["phase"] = "commentary",
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "output_text", ["annotations"] = new JsonArray(), ["logprobs"] = new JsonArray(), ["text"] = text
        })
    };

    public static JsonObject Reasoning(string seal) => new()
    {
        ["type"] = "reasoning", ["id"] = $"rs_{seal}", ["encrypted_content"] = seal,
        ["summary"] = new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = "Thinking." })
    };

    public static JsonObject Call(string id, string arguments = "{}") => new()
    {
        ["type"] = "function_call", ["id"] = $"fc_{id}", ["call_id"] = id, ["name"] = "look", ["arguments"] = arguments, ["status"] = "completed"
    };

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }

    private async Task LineAsync(HttpContext http)
    {
        var authorization = http.Request.Headers.Authorization.ToString();
        if (Refuses(authorization) is { } refused)
        {
            http.Response.StatusCode = (int)refused;
            return;
        }

        if (LongestMessage is { } longest)
        {
            http.Response.Headers["x-codex-websocket-max-message-bytes"] = longest.ToString();
        }

        var line = Interlocked.Increment(ref _lines);
        using var socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { DangerousEnableCompression = true });
        Interlocked.Increment(ref _open);
        (string Id, IReadOnlyList<JsonNode> Held)? last = null;
        try
        {
            while (await ReceivedAsync(socket, http.RequestAborted) is { } text)
            {
                var body = JsonNode.Parse(text)!.AsObject();
                var after = body["previous_response_id"]?.GetValue<string>();
                if (after is not null && (Forgets || last?.Id != after))
                {
                    last = null;
                    await SayAsync(socket, Refused(400, "previous_response_not_found").Events![0]);
                    continue;
                }

                IReadOnlyList<JsonNode> held = [.. after is null ? [] : last!.Value.Held, .. body["input"]!.AsArray().Select(i => i!.DeepClone())];
                var asked = new Asked("socket", line, authorization, http.Request.Headers["session-id"].FirstOrDefault(), body, held, Encoding.UTF8.GetByteCount(text));
                _asked.Enqueue(asked);
                var answer = Answers(asked);
                var id = $"resp_{Interlocked.Increment(ref _answers)}";
                foreach (var said in EventsOf(id, answer))
                {
                    await SayAsync(socket, said);
                    if (JsonNode.Parse(said)!["type"]!.GetValue<string>() == "response.created")
                    {
                        await Task.Delay(answer.ThinksFor, http.RequestAborted);
                    }
                }

                last = answer.Events is null ? (id, [.. held, .. answer.Items]) : null;
                if (answer.ThenCloses)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "idle", CancellationToken.None);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // The other end hung up.
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    private async Task<IResult> PostAsync(string by, HttpContext http, CancellationToken ct)
    {
        await using var sent = http.Request.Headers.ContentEncoding == "zstd"
            ? new ZstandardStream(http.Request.Body, CompressionMode.Decompress)
            : http.Request.Body;
        using var reader = new StreamReader(sent);
        var text = await reader.ReadToEndAsync(ct);
        var body = JsonNode.Parse(text)!.AsObject();
        var asked = new Asked(by, 0, http.Request.Headers.Authorization.ToString(), http.Request.Headers["session-id"].FirstOrDefault(), body,
            [.. body["input"]!.AsArray().Select(i => i!)], Encoding.UTF8.GetByteCount(text));
        _asked.Enqueue(asked);
        var events = EventsOf($"resp_{Interlocked.Increment(ref _answers)}", Answers(asked));
        return Results.Text(string.Concat(events.Select(e => $"data: {e}\n\n")), "text/event-stream");
    }

    private static IReadOnlyList<string> EventsOf(string id, Answer answer)
    {
        if (answer.Events is { } events)
        {
            return events;
        }

        JsonObject response(string status) => new()
        {
            ["id"] = id, ["object"] = "response", ["created_at"] = 1788300608, ["status"] = status, ["model"] = "gpt-6-luna", ["output"] = new JsonArray()
        };
        var completed = response("completed");
        completed["usage"] = new JsonObject { ["input_tokens"] = 3, ["output_tokens"] = 2, ["total_tokens"] = 5 };
        return
        [
            // Told on a plan's socket beside the answer, and no part of it.
            """{"type":"codex.rate_limits","plan_type":"pro"}""",
            new JsonObject { ["type"] = "response.created", ["response"] = response("in_progress") }.ToJsonString(),
            .. answer.Items.SelectMany(Said),
            new JsonObject { ["type"] = "response.completed", ["response"] = completed }.ToJsonString()
        ];
    }

    private static IReadOnlyList<string> Said(JsonObject item, int index)
    {
        var added = new JsonObject { ["type"] = "response.output_item.added", ["output_index"] = index, ["item"] = Begun(item) };
        var done = new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = index, ["item"] = item.DeepClone() };
        if (item["summary"]?[0]?["text"] is { } thought)
        {
            JsonObject summary(string what, string field, JsonNode said) => new()
            {
                ["type"] = $"response.reasoning_summary_{what}", ["output_index"] = index, ["item_id"] = item["id"]!.DeepClone(), ["summary_index"] = 0,
                [field] = said.DeepClone()
            };
            return [added.ToJsonString(), summary("text.delta", "delta", thought).ToJsonString(), summary("text.done", "text", thought).ToJsonString(), done.ToJsonString()];
        }

        if (item["content"]?[0]?["text"] is not { } text)
        {
            return [added.ToJsonString(), done.ToJsonString()];
        }

        var delta = new JsonObject
        {
            ["type"] = "response.output_text.delta", ["output_index"] = index, ["item_id"] = "msg_1", ["content_index"] = 0,
            ["delta"] = text.DeepClone()
        };
        return [added.ToJsonString(), delta.ToJsonString(), done.ToJsonString()];
    }

    private static JsonNode Begun(JsonObject item)
    {
        var begun = item.DeepClone().AsObject();
        if (begun.ContainsKey("content"))
        {
            begun["content"] = new JsonArray();
        }

        begun.Remove("encrypted_content");
        if (begun.ContainsKey("summary"))
        {
            begun["summary"] = new JsonArray();
        }

        if (begun.ContainsKey("arguments"))
        {
            begun["arguments"] = "";
        }

        return begun;
    }

    private static async Task<string?> ReceivedAsync(WebSocket socket, CancellationToken ct)
    {
        using var message = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await socket.ReceiveAsync(chunk.AsMemory(), ct);
            if (read.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(chunk, 0, read.Count);
            if (read.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }

    private static Task SayAsync(WebSocket socket, string said) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(said), WebSocketMessageType.Text, true, CancellationToken.None);
}