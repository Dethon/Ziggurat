using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs;

namespace Infrastructure.Agents.ChatClients;

internal static class OpenRouterHttpHelpers
{
    public static async Task PrepareRequestBodyAsync(
        HttpRequestMessage request, string? sessionId, ProviderRouting? providerRouting,
        CancellationToken ct, HeldMedia? media = null)
    {
        if (request.Method != HttpMethod.Post ||
            request.Content?.Headers.ContentType?.MediaType?
                .Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return;
        }

        var body = await request.Content.ReadAsStringAsync(ct);

        if (JsonNode.Parse(body) is not JsonObject obj)
        {
            return;
        }

        // Reasoning a ChatGPT plan sealed, in a thread whose household is billed here now.
        ChatGptPlanWire.Unmark(obj);

        LeadingInstructions.Apply(obj);
        PersistentReasoning.AsOpenRouter(obj);

        // Pin the conversation to one provider so its prompt cache stays warm. Without this,
        // OpenRouter derives the sticky-routing key from a message hash, which churns every turn
        // because the opening bytes (timestamp prefix, memory context, "Today is ...") change.
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            obj["session_id"] = sessionId;
        }

        // Ask for the usage breakdown. `cost` arrives without this, but prompt_tokens_details —
        // which carries cached_tokens — does not, and that counter is the only direct measure of
        // whether the ~17k static prefix is actually being served from the provider's prompt cache.
        obj["usage"] = new JsonObject { ["include"] = true };

        // Anthropic's models cache only when the request asks them to; every other model here
        // caches by itself. One top-level directive lets the provider place the breakpoint at the
        // end of what repeats and move it as the conversation grows — per-block directives are
        // not exposed on this wire. Sent to nobody else: on GLM and Mistral the second request of
        // a conversation came back uncached more often with it than without (2026-10-10).
        if (IsAnthropic(obj["model"]))
        {
            obj["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }

        // Muse Ember's reasoning goes back as the sealed copy it issued and nothing beside it. The
        // adapter writes a summary part into every reasoning item, an empty one when the model
        // streamed none, and the model's Google endpoint refuses the item for it ("Reasoning input
        // must contain only encrypted_content."), on the first request after a tool call. Scoped
        // to the model because the others need what goes here: DeepSeek's own host refuses a call
        // whose reasoning text was taken away.
        //
        // What it said before a call goes back as the commentary it was. The model marks such a
        // message (`phase`) and the adapter keeps no phase, so it went back looking like an answer
        // the turn had ended on, with a call after it; shown that, the model ended its next turn on
        // the word and called nothing (Meta's endpoint, 12 follow-ups of 20; none of 22 with the
        // mark, 2026-12-09). Put back by where the message stands rather than kept from the stream,
        // so a thread stored before this reads the same.
        if (IsMuseEmber(obj["model"]) && obj["input"] is JsonArray input)
        {
            obj["input"] = CommentaryBeforeCalls(SealedReasoningOnly(input));
        }

        // Per-agent provider routing. Omitted entirely when unset: OpenRouter's balanced load
        // balancing has no explicit `sort` value and is only reachable by sending no `sort` and
        // no `order` at all.
        //
        // Routing is a deployment constraint and applies to override turns too — every
        // `patchableModels` entry must be servable under the configured routing, or the
        // config is wrong.
        var provider = BuildProviderNode(providerRouting);

        // A strict schema is a contract the caller parses the answer against, and a provider that
        // ignores the parameter answers in prose. OpenRouter then routes only among providers that
        // honour every parameter sent — inside whatever the routing above already narrowed it to,
        // so the deployment's pins hold. Read off the body because that is where the turn's format
        // and the client's routing first meet. A non-strict schema is a hint its reader tolerates
        // missing, and its routing stays as configured.
        if (AsksForStrictSchema(obj))
        {
            provider ??= new JsonObject();
            provider["require_parameters"] = true;
        }

        if (provider is not null)
        {
            obj["provider"] = provider;
        }

        request.Content = (media ?? new HeldMedia()).AsContent(obj.ToJsonString());
    }

    private static bool AsksForStrictSchema(JsonObject body) =>
        body["text"]?["format"] is JsonObject format
        && format["type"] is JsonValue type && type.TryGetValue<string>(out var kind) && kind == "json_schema"
        && format["strict"] is JsonValue strict && strict.TryGetValue<bool>(out var isStrict) && isStrict;

    // `anthropic/…`, and OpenRouter's `~anthropic/…-latest` aliases for the same models.
    private static bool IsAnthropic(JsonNode? model) =>
        model is JsonValue value
        && value.TryGetValue<string>(out var id)
        && id.TrimStart('~').StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase);

    private static bool IsMuseEmber(JsonNode? model) =>
        model is JsonValue value
        && value.TryGetValue<string>(out var id)
        && id.StartsWith("meta/muse-ember", StringComparison.OrdinalIgnoreCase);

    // A reasoning item with a sealed copy keeps it and loses its text; one with none — another
    // model's, from a thread whose model changed — is no reasoning this model can be handed.
    private static JsonArray SealedReasoningOnly(JsonArray input)
    {
        var kept = new JsonArray();
        foreach (var item in input)
        {
            if (item is not JsonObject reasoning || !IsReasoning(reasoning))
            {
                kept.Add(item?.DeepClone());
                continue;
            }

            if (reasoning["encrypted_content"] is not JsonValue seal
                || !seal.TryGetValue<string>(out var sealedCopy) || string.IsNullOrEmpty(sealedCopy))
            {
                continue;
            }

            var copy = (JsonObject)reasoning.DeepClone();
            copy["summary"] = new JsonArray();
            copy.Remove("content");
            kept.Add(copy);
        }

        return kept;
    }

    // An assistant message is commentary when the model went on to call before anybody spoke again:
    // a call comes after it, whatever it reasoned in between, ahead of the next message. The answer
    // a turn ended on has the next turn's message after it, and is left as it was; so is a message
    // that already says its phase.
    private static JsonArray CommentaryBeforeCalls(JsonArray input)
    {
        var items = input.Select(item => item as JsonObject).ToList();
        var marked = items
            .Select((item, index) => item is not null && IsAssistantMessage(item) && !item.ContainsKey("phase")
                                     && items.Skip(index + 1).TakeWhile(next => !IsOfType(next, "message"))
                                         .Any(next => IsOfType(next, "function_call")))
            .ToList();

        return
        [
            .. input.Select((item, index) =>
            {
                var copy = item?.DeepClone();
                if (marked[index])
                {
                    copy!["phase"] = "commentary";
                }

                return copy;
            })
        ];
    }

    private static bool IsAssistantMessage(JsonObject item) =>
        IsOfType(item, "message")
        && item["role"] is JsonValue role && role.TryGetValue<string>(out var who) && who == "assistant";

    private static bool IsReasoning(JsonObject item) => IsOfType(item, "reasoning");

    private static bool IsOfType(JsonObject? item, string type) =>
        item?["type"] is JsonValue value && value.TryGetValue<string>(out var kind) && kind == type;

    internal static JsonObject? BuildProviderNode(ProviderRouting? routing)
    {
        if (routing is null || routing.IsEmpty)
        {
            return null;
        }

        var node = new JsonObject();

        if (routing.Sort is { } sort)
        {
            node["sort"] = sort.ToString().ToLowerInvariant();
        }

        AddSlugs(node, "order", routing.Order);
        AddSlugs(node, "only", routing.Only);
        AddSlugs(node, "ignore", routing.Ignore);

        if (routing.AllowFallbacks is { } allowFallbacks)
        {
            node["allow_fallbacks"] = allowFallbacks;
        }

        AddThreshold(node, "preferred_min_throughput", routing.PreferredMinThroughput);
        AddThreshold(node, "preferred_max_latency", routing.PreferredMaxLatency);
        AddMaxPrice(node, routing.MaxPrice);

        return node;
    }

    private static void AddSlugs(JsonObject node, string key, string[]? slugs)
    {
        if (slugs is not { Length: > 0 })
        {
            return;
        }

        node[key] = new JsonArray(slugs.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
    }

    private static void AddThreshold(JsonObject node, string key, ProviderThreshold? threshold)
    {
        if (threshold is null || threshold.IsEmpty)
        {
            return;
        }

        // A bare number is OpenRouter's documented shorthand for the p50 cutoff, so a p50-only
        // threshold goes out in the shape its own examples use rather than a one-key object.
        if (threshold is { P50: { } p50, P75: null, P90: null, P99: null })
        {
            node[key] = p50;
            return;
        }

        var cutoffs = new JsonObject();

        AddCutoff(cutoffs, "p50", threshold.P50);
        AddCutoff(cutoffs, "p75", threshold.P75);
        AddCutoff(cutoffs, "p90", threshold.P90);
        AddCutoff(cutoffs, "p99", threshold.P99);

        node[key] = cutoffs;
    }

    private static void AddMaxPrice(JsonObject node, ProviderMaxPrice? maxPrice)
    {
        if (maxPrice is null || maxPrice.IsEmpty)
        {
            return;
        }

        var ceilings = new JsonObject();

        AddCutoff(ceilings, "prompt", maxPrice.Prompt);
        AddCutoff(ceilings, "completion", maxPrice.Completion);
        AddCutoff(ceilings, "request", maxPrice.Request);
        AddCutoff(ceilings, "image", maxPrice.Image);

        node["max_price"] = ceilings;
    }

    private static void AddCutoff(JsonObject node, string key, double? cutoff)
    {
        if (cutoff is { } value)
        {
            node[key] = value;
        }
    }

    public static HttpContent WrapWithUsageTee(
        HttpContent inner, ConcurrentQueue<decimal> costQueue, ConcurrentQueue<long> cachedQueue,
        ServedRouteSink routeSink)
    {
        return new TeeHttpContent(inner, costQueue, cachedQueue, routeSink);
    }

    // Where this provider puts the usage block: at the root of a Chat Completions chunk, and under
    // `response` in the Responses wire's `response.completed` event. One resolver, so the two
    // extractors below cannot disagree about which wire they are reading.
    private static bool TryGetUsage(JsonElement root, out JsonElement usage)
    {
        if (root.TryGetProperty("usage", out usage) && usage.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (root.TryGetProperty("response", out var response) &&
            response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("usage", out usage) &&
            usage.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        usage = default;
        return false;
    }

    internal static long? ExtractCachedTokensFromSseData(string data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (!TryGetUsage(doc.RootElement, out var usage))
            {
                return null;
            }

            // The counter moved names with the wire: prompt_tokens_details on Chat Completions,
            // input_tokens_details on Responses. Either way it is the only direct measure of
            // whether the static prefix is served from the provider's prompt cache.
            foreach (var name in (string[])["prompt_tokens_details", "input_tokens_details"])
            {
                if (usage.TryGetProperty(name, out var details) &&
                    details.ValueKind == JsonValueKind.Object &&
                    details.TryGetProperty("cached_tokens", out var cached) &&
                    cached.ValueKind == JsonValueKind.Number)
                {
                    return cached.GetInt64();
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Read with the same two-level resolution the usage block needs, and for the same reason: the
    // Chat Completions wire puts both fields at the root of a chunk, the Responses wire puts them
    // under `response`. Neither is in the typed response, so this is the only place either can be
    // read without asking OpenRouter about the generation afterwards.
    internal static ServedRoute? ExtractRouteFromSseData(string data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("response", out var response) &&
                response.ValueKind == JsonValueKind.Object &&
                (response.TryGetProperty("model", out _) || response.TryGetProperty("provider", out _)
                 || response.TryGetProperty("id", out _)))
            {
                root = response;
            }

            var model = ReadString(root, "model");
            var provider = ReadString(root, "provider");
            // OpenRouter's own id for the generation, and the only handle on the wire that the
            // provider name can be recovered from where the stream does not carry it.
            var generation = ReadString(root, "id") is { } id && id.StartsWith("gen-", StringComparison.Ordinal)
                ? id
                : null;

            return model is null && provider is null && generation is null
                ? null
                : new ServedRoute(model, provider, generation);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static decimal? ExtractCostFromSseData(string data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (!TryGetUsage(doc.RootElement, out var usage))
            {
                return null;
            }

            if (!usage.TryGetProperty("cost", out var cost) ||
                cost.ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            return cost.GetDecimal();
        }
        catch { return null; }
    }

    private sealed class TeeHttpContent(
        HttpContent inner, ConcurrentQueue<decimal> costQueue,
        ConcurrentQueue<long> cachedQueue, ServedRouteSink routeSink) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var innerStream = await inner.ReadAsStreamAsync();
            await innerStream.CopyToAsync(stream);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync()
        {
            return new UsageTeeStream(await inner.ReadAsStreamAsync(), costQueue, cachedQueue, routeSink);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    // Reasoning needs no tap on this wire: the Responses adapter surfaces reasoning deltas as
    // TextReasoningContent itself. Cost and the cache counter are OpenRouter extensions the typed
    // usage drops, so they are still read off the stream on the way past.
    private sealed class UsageTeeStream(
        Stream inner, ConcurrentQueue<decimal> costQueue,
        ConcurrentQueue<long> cachedQueue, ServedRouteSink routeSink) : Stream
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly StringBuilder _buffer = new();

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                ProcessBytes(buffer.AsSpan(offset, read));
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                ProcessBytes(buffer.Span[..read]);
            }

            return read;
        }

        // The one the SDK reads with: the base's own reads a thread of the pool still, and past any stop.
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void ProcessBytes(ReadOnlySpan<byte> bytes)
        {
            // Rented, never on the stack: a read is as large as what was sent, and an overflow ends the process
            // where the catch below cannot see it.
            var chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(bytes.Length));
            try
            {
                _decoder.Convert(bytes, chars, flush: false, out _, out var charsUsed, out _);
                _buffer.Append(chars, 0, charsUsed);

                var text = _buffer.ToString();
                if (!text.Contains('\n'))
                {
                    return;
                }

                var lines = text.Split('\n');
                _buffer.Clear().Append(lines[^1]);
                var dataPayloads = lines
                    .Take(lines.Length - 1)
                    .Select(l => l.TrimEnd('\r'))
                    .Where(l => l.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l[5..].Trim())
                    .Where(d => d.Length > 0 && d != "[DONE]")
                    .ToArray();

                foreach (var cost in dataPayloads
                    .Select(ExtractCostFromSseData)
                    .Where(c => c is not null))
                {
                    costQueue.Enqueue(cost!.Value);
                }

                foreach (var cached in dataPayloads
                    .Select(ExtractCachedTokensFromSseData)
                    .Where(c => c is not null))
                {
                    cachedQueue.Enqueue(cached!.Value);
                }

                // One slot rather than a queue, unlike cost and the cache counter: every chunk of a
                // Chat Completions stream names the model, and nothing in a deployment ever reads
                // this back — a queue would grow for the lifetime of the client with nobody
                // draining it.
                dataPayloads
                    .Select(ExtractRouteFromSseData)
                    .Where(route => route is not null)
                    .ToList()
                    .ForEach(route => routeSink.Record(route!));
            }
            catch
            {
                // best-effort
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
            }
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}