using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.Channel;

namespace Infrastructure.Agents.ChatClients;

// A request written for OpenRouter's Responses wire said as OpenAI takes one paid for by a ChatGPT plan
// (Sign in with ChatGPT, "Responses API requirements", 2026-12), and what comes back marked so it can
// be told from OpenRouter's.
//
// Reasoning is sealed for whoever it was issued to: OpenRouter's account cannot open the plan's, nor
// the plan OpenRouter's, and a request carrying the other's is refused. A thread outlives a switch
// between the two, so the plan's is marked with its sign-in on the way in, and each side is sent only
// its own (Unmarked takes the marked away from a request to OpenRouter).
internal static partial class ChatGptPlanWire
{
    public const string SessionHeader = "session-id";

    private const string SealMark = "chatgpt-plan:";
    private const string SealField = "encrypted_content";
    private const string SealedReasoning = "reasoning.encrypted_content";

    // As OpenAI's cache key may be long.
    private const int CacheKeyLength = 64;

    private static readonly string[] _unsupported =
    [
        "background", "conversation", "max_output_tokens", "max_tool_calls", "metadata", "moderation", "multi_agent",
        "previous_response_id", "prompt", "prompt_cache_retention", "safety_identifier", "temperature", "top_logprobs",
        "top_p", "truncation", "user"
    ];

    // Weakest first: an effort the plan's model does not take becomes the nearest it does.
    private static readonly string[] _efforts =
        ["none", "minimal", "low", "medium", "high", "xhigh", "max", AgentConfigPatch.PersistentEffort];

    public static string? ModelOf(JsonObject body) => Text(body["model"]);

    // Audio and video are no input of this flow, whatever the model hears or sees elsewhere.
    public static bool HasSoundOrVideo(JsonObject body) =>
        Input(body).Any(item => Parts(item["content"]).Concat(Parts(item["output"]))
            .Any(part => Text(part["type"]) is "input_audio" or "input_video"));

    // What a conversation's calls are kept together by, so each finds the prompt the last one left cached.
    public static string? CacheKeyOf(string? sessionId) =>
        string.IsNullOrWhiteSpace(sessionId) ? null
        : sessionId.Length <= CacheKeyLength ? sessionId
        : sessionId[^CacheKeyLength..];

    public static PlanRequest AsPlan(JsonObject body, ChatGptPlanModel model, string connection, string? sessionId, DateTimeOffset now)
    {
        var plan = (JsonObject)body.DeepClone();
        foreach (var field in _unsupported)
        {
            plan.Remove(field);
        }

        // By OpenRouter's id for the model, which the plan's name then takes the place of.
        LeadingInstructions.Apply(plan);
        plan["model"] = model.Name;
        plan["store"] = false;
        plan["stream"] = true;
        plan["include"] = new JsonArray([
            .. (plan["include"] as JsonArray ?? []).Select(Text).OfType<string>().Append(SealedReasoning).Distinct().Select(i => (JsonNode?)i)
        ]);
        if (CacheKeyOf(sessionId) is { } cacheKey)
        {
            plan["prompt_cache_key"] = cacheKey;
        }

        var effort = plan["reasoning"] is JsonObject asked && Text(asked["effort"]) is { } named ? Nearest(named, model.Efforts) : null;
        if (effort is not null)
        {
            plan["reasoning"]!["effort"] = PersistentReasoning.OnPlan(effort);
        }

        var items = Input(plan).Select(item => AsPlanItem(item, connection)).OfType<JsonNode>().ToList();
        var saidLast = effort is null ? [] : PersistentReasoning.SaidLastOnPlan(effort, now);
        // Function tools are refused at the top level; here they are the first thing the model is told.
        if (plan["tools"] is JsonArray { Count: > 0 } tools)
        {
            items.Insert(0, new JsonObject
            {
                ["type"] = "additional_tools", ["role"] = "developer", ["tools"] = tools.DeepClone()
            });
        }

        plan.Remove("tools");
        plan["input"] = new JsonArray([.. items, .. saidLast]);
        return new PlanRequest(plan, items, saidLast);
    }

    // What an item of a conversation says, the same of one OpenAI wrote and of that one written back to it:
    // the agent keeps no id, status or phase of an answer, no log of its words, and a call's arguments as
    // data. Null where a request would not carry it: a word nobody said, reasoning with nothing sealed.
    public static string? SaidOf(JsonNode node) => node switch
    {
        JsonObject item when Text(item["type"]) == "reasoning" =>
            Text(item[SealField]) is { Length: > 0 } seal ? $"reasoning {seal}" : null,
        JsonObject item when Text(item["type"]) == "function_call" =>
            $"call {Text(item["call_id"])} {Text(item["name"])} {ArgumentsOf(Text(item["arguments"]))}",
        JsonObject item when Text(item["role"]) == "assistant" =>
            string.Concat(Parts(item["content"]).Select(part => Text(part["text"])).Prepend(Text(item["content"]))) is { Length: > 0 } said
                ? $"assistant {said}"
                : null,
        _ => node.ToJsonString()
    };

    private static string ArgumentsOf(string? written)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(written) ? "{}" : written)?.ToJsonString() ?? "{}";
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return written!;
        }
    }

    // A request to OpenRouter with no reasoning of a plan's in it. Its readable summary stays for a model
    // that must be handed what it said before a call (DeepSeek's own host refuses one without), and the
    // item goes whole where there is none, or where the model is OpenAI's, which takes reasoning sealed.
    public static void Unmark(JsonObject body)
    {
        if (body["input"] is not JsonArray input || !input.Any(item => MarkedSeal(item) is not null))
        {
            return;
        }

        var sealedOnly = ModelOf(body)?.StartsWith("openai/", StringComparison.OrdinalIgnoreCase) == true;
        body["input"] = new JsonArray([
            .. input.Select(item =>
            {
                if (MarkedSeal(item) is null)
                {
                    return item?.DeepClone();
                }

                if (sealedOnly || !Parts(item!["summary"]).Any(part => !string.IsNullOrWhiteSpace(Text(part["text"]))))
                {
                    return null;
                }

                var readable = (JsonObject)item.DeepClone();
                readable.Remove(SealField);
                return readable;
            }).OfType<JsonNode>()
        ]);
    }

    // A line of the plan's answer with any seal in it marked. Matched on the field and not parsed: a
    // quote inside a string is escaped, so the field's name between bare quotes is the field.
    public static string Marked(string line, string connection) =>
        line.Contains(SealField, StringComparison.Ordinal)
            ? SealValue().Replace(line, match => $"{match.Value}{SealMark}{connection}:")
            : line;

    // What an event of the stream says has happened: nothing yet (the response was opened), that it
    // failed and the code it gave, or that there is something to show.
    public static (bool Opening, PlanError? Failed) Read(string data)
    {
        try
        {
            using var parsed = JsonDocument.Parse(data);
            var root = parsed.RootElement;
            return Text(root, "type") switch
            {
                "response.created" or "response.in_progress" or "response.queued" => (true, null),
                "response.failed" => (false, root.TryGetProperty("response", out var response) ? ErrorOf(response) : PlanError.Unsaid),
                "error" => (false, Text(root, "code") is null ? ErrorOf(root) : AsError(root)),
                _ => (false, null)
            };
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    // What a refused request's body says was wrong, which may be no more than {"detail": …}.
    public static PlanError ErrorOf(string body)
    {
        try
        {
            using var parsed = JsonDocument.Parse(body);
            return ErrorOf(parsed.RootElement);
        }
        catch (JsonException)
        {
            return PlanError.Unsaid;
        }
    }

    private static PlanError ErrorOf(JsonElement element) =>
        element.ValueKind != JsonValueKind.Object ? PlanError.Unsaid
        : element.TryGetProperty("error", out var error) ? AsError(error)
        : new PlanError(null, null, Text(element, "detail"));

    private static PlanError AsError(JsonElement error) => new(Text(error, "code"), Text(error, "param"), Text(error, "message"));

    private static JsonObject? AsPlanItem(JsonObject item, string connection)
    {
        var copy = (JsonObject)item.DeepClone();
        if (Text(copy["type"]) == "reasoning")
        {
            var mark = $"{SealMark}{connection}:";
            if (MarkedSeal(copy) is not { } marked || !marked.StartsWith(mark, StringComparison.Ordinal))
            {
                return null;
            }

            copy[SealField] = marked[mark.Length..];
            return copy;
        }

        // Nothing is stored there to be found by an id, and another host's is in no form it takes.
        copy.Remove("id");
        if (Text(copy["role"]) == "system")
        {
            copy["role"] = "developer";
        }

        return copy;
    }

    private static string Nearest(string effort, IReadOnlyList<string>? taken)
    {
        var asked = Array.IndexOf(_efforts, effort);
        return taken is not { Count: > 0 } || taken.Contains(effort) || asked < 0
            ? effort
            : taken.Where(_efforts.Contains).MinBy(e => Math.Abs(Array.IndexOf(_efforts, e) - asked)) ?? effort;
    }

    private static string? MarkedSeal(JsonNode? item) =>
        item is JsonObject reasoning && Text(reasoning[SealField]) is { } seal && seal.StartsWith(SealMark, StringComparison.Ordinal)
            ? seal
            : null;

    private static IEnumerable<JsonObject> Input(JsonObject body) => Parts(body["input"]);

    private static IEnumerable<JsonObject> Parts(JsonNode? node) => (node as JsonArray ?? []).OfType<JsonObject>();

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex("\"encrypted_content\"\\s*:\\s*\"(?=[^\"])", RegexOptions.CultureInvariant)]
    private static partial Regex SealValue();
}

// A request as a plan takes it. Held: its input as far as the conversation holds it, which the next request says
// again. SaidLast: what is said of this one request, after everything, and never again.
internal sealed record PlanRequest(JsonObject Body, IReadOnlyList<JsonNode> Held, IReadOnlyList<JsonNode> SaidLast);

// What OpenAI said was wrong with a call: the code decides, the rest is for the log, where it is the one
// word of why a plan is not being used while OpenRouter answers in its place.
internal sealed record PlanError(string? Code, string? Param, string? Message)
{
    private const int MessageShown = 300;

    public static readonly PlanError Unsaid = new(null, null, null);

    public override string ToString() =>
        $"{Code ?? "no code"}{(Param is null ? "" : $", param {Param}")}{(Message is null ? "" : $": {Message[..Math.Min(Message.Length, MessageShown)]}")}";
}

// The plan's answer as it streams: what was read of it to see whether it had failed, then the rest, a
// line at a time, its seals marked. A failure later than that is the turn's, as a provider's is
// anywhere, and is said to `failed` so the next call goes elsewhere.
internal sealed class ChatGptPlanStream(
    Stream inner, byte[] opened, string connection, Action<string?> failed, IDisposable owner) : Stream
{
    private readonly byte[] _chunk = new byte[16 * 1024];
    private readonly MemoryStream _line = new();
    private ReadOnlyMemory<byte> _opened = opened;
    private ReadOnlyMemory<byte> _ready;
    private bool _ended;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_ready.IsEmpty && !_ended)
        {
            if (!_opened.IsEmpty)
            {
                Take(_opened.Span);
                _opened = default;
                continue;
            }

            Take(_chunk.AsSpan(0, await inner.ReadAsync(_chunk, cancellationToken)));
        }

        return Give(buffer.Span);
    }

    // The one the SDK reads with, which the base would answer by the read below, a thread held still for it.
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        while (_ready.IsEmpty && !_ended)
        {
            if (!_opened.IsEmpty)
            {
                Take(_opened.Span);
                _opened = default;
                continue;
            }

            Take(_chunk.AsSpan(0, inner.Read(_chunk, 0, _chunk.Length)));
        }

        return Give(buffer.AsSpan(offset, count));
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            owner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Give(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _ready.Length);
        _ready.Span[..count].CopyTo(buffer);
        _ready = _ready[count..];
        return count;
    }

    // Whole lines alone are given on; nothing read is the end, which gives what is left of one.
    private void Take(ReadOnlySpan<byte> read)
    {
        _ended = read.IsEmpty;
        var whole = _ended ? 0 : read.LastIndexOf((byte)'\n') + 1;
        _line.Write(read[..whole]);
        if (whole == 0 && !_ended)
        {
            _line.Write(read);
            return;
        }

        var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
        _line.SetLength(0);
        _line.Write(read[whole..]);
        _ready = Encoding.UTF8.GetBytes(string.Join('\n', text.Split('\n').Select(Line)));
    }

    private string Line(string line)
    {
        if (line.StartsWith("data:", StringComparison.Ordinal)
            && (line.Contains("\"response.failed\"", StringComparison.Ordinal) || line.Contains("\"type\":\"error\"", StringComparison.Ordinal))
            && ChatGptPlanWire.Read(line[5..]).Failed is { } failure)
        {
            failed(failure.Code);
        }

        return ChatGptPlanWire.Marked(line, connection);
    }
}