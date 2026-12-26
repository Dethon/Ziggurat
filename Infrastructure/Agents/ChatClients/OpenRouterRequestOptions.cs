using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

// What a turn's options ask that the adapter would not send as it was asked: a strict schema as it was
// written, and an effort by its own name. `modelOwnEfforts` names the efforts only some models take.
internal sealed class OpenRouterRequestOptions(Func<string, IReadOnlyList<string>> modelOwnEfforts)
{
    // Set by McpAgent on a turn whose message asked for a format. Deliberately not the adapter's
    // own `strict` key: that one is a single switch for the format and every tool, and a strict
    // tool has its parameter schema rewritten — an optional parameter made required. Only the
    // answer's schema is asked to be strict; the tools go out as they would on any other turn.
    public const string StrictResponseFormatKey = "ziggurat.strictResponseFormat";

    // Set by McpAgent to an OpenRouter effort name the options' ReasoningEffort can only approximate.
    // A host that is not OpenRouter drops it and gets the approximation (LemonadeChatClient).
    public const string ExactReasoningEffortKey = "ziggurat.exactReasoningEffort";

    public static bool AsksStrictFormat(ChatOptions? options) =>
        options is { ResponseFormat: ChatResponseFormatJson { Schema: not null } }
        && options.AdditionalProperties?.TryGetValue(StrictResponseFormatKey, out var strict) == true
        && strict is true;

    public bool IsPersistent(string? effort, string model) =>
        effort is AgentConfigPatch.PersistentEffort && modelOwnEfforts(model).Contains(AgentConfigPatch.PersistentEffort);

    public ChatOptions? AsSent(ChatOptions? options, string model) =>
        WithExactReasoningEffort(WithVerbatimStrictSchema(options), model);

    // OpenRouter takes two efforts Microsoft.Extensions.AI has no member for, minimal and max
    // (ReasoningLevel). One goes out by its own name through the raw options, which the adapter only
    // fills where nobody set them; the summary is set beside it as the adapter would have set it.
    //
    // An effort only some models take (persistent) is written for those alone: OpenRouter refuses the
    // request of any other for an effort it does not know, so that one is asked for the most it does.
    // What the name becomes on the wire is the wire's (PersistentReasoning).
    public ChatOptions? WithExactReasoningEffort(ChatOptions? options, string model)
    {
        if (options?.AdditionalProperties?.TryGetValue(ExactReasoningEffortKey, out var value) != true
            || value is not string asked)
        {
            return options;
        }

        var name = AgentConfigPatch.SupportedEfforts.Contains(asked) || modelOwnEfforts(model).Contains(asked) ? asked : "max";
        return WithRaw(options, raw => raw.ReasoningOptions = new ResponseReasoningOptions
        {
            ReasoningEffortLevel = new ResponseReasoningEffortLevel(name),
            ReasoningSummaryVerbosity = options.Reasoning?.Output switch
            {
                ReasoningOutput.Summary => ResponseReasoningSummaryVerbosity.Concise,
                ReasoningOutput.Full => ResponseReasoningSummaryVerbosity.Detailed,
                _ => (ResponseReasoningSummaryVerbosity?)null
            }
        });
    }

    // A strict schema goes out as it was written. The adapter would otherwise rewrite it into the
    // subset it assumes strict mode takes — moving `minimum`, `maximum` and their kind into the
    // description, where nothing enforces them — and the schema a channel asked for is a contract
    // it parses the answer against, not a hint. Pre-setting the text format through the raw
    // options is the adapter's own way in; it only fills a format nobody set. A non-strict
    // schema keeps the adapter's handling, which is what memory's lenient readers were built on.
    private static ChatOptions? WithVerbatimStrictSchema(ChatOptions? options)
    {
        if (!AsksStrictFormat(options) || options!.ResponseFormat is not ChatResponseFormatJson { Schema: { } schema } json)
        {
            return options;
        }

        return WithRaw(options, raw =>
        {
            raw.TextOptions ??= new ResponseTextOptions();
            raw.TextOptions.TextFormat = ResponseTextFormat.CreateJsonSchemaFormat(
                json.SchemaName ?? "json_schema",
                BinaryData.FromString(schema.GetRawText()),
                json.SchemaDescription,
                jsonSchemaIsStrict: true);
        });
    }

    private static ChatOptions WithRaw(ChatOptions options, Action<CreateResponseOptions> set)
    {
        var shaped = options.Clone();
        var inner = options.RawRepresentationFactory;
        shaped.RawRepresentationFactory = client =>
        {
            var raw = inner?.Invoke(client) as CreateResponseOptions ?? new CreateResponseOptions();
            set(raw);
            return raw;
        };
        return shaped;
    }
}