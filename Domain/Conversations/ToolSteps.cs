using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs.WebChat;
using Domain.Tools.Ask;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// The one shaping of a tool call and its answer for a reader, used as the call streams and as the
// history is read back, so what a page drew live and what it draws after a reload are the same text.
// A long value is cut where it stands and says how much was left out — a file write's content, a web
// page's text, a command's output — so a call's arguments stay JSON a page can lay out, and a history
// read (asked again several times as a turn is kept) stays small.
public static class ToolSteps
{
    public const int MaxStringLength = 2000;
    public const int MaxTextLength = 6000;
    public const int MaxReasoningLength = 16000;

    public static ToolCallStep Call(FunctionCallContent call) => new()
    {
        CallId = call.CallId,
        Name = call.Name,
        Arguments = Shape(JsonSerializer.SerializeToNode(call.Arguments ?? new Dictionary<string, object?>(),
            AIJsonUtilities.DefaultOptions)) ?? "{}"
    };

    // A call as its group draws it folded, its detail left out until the group is opened. The model's question
    // to the person keeps its own, which the words before it are read against (AskedQuestion).
    public static ToolCallStep CallOutline(FunctionCallContent call) =>
        call.Name == AskPersonTool.Callable ? Call(call) : new ToolCallStep { CallId = call.CallId, Name = call.Name };

    public static ToolCallStep ResultOutline(FunctionResultContent result) => new()
    {
        CallId = result.CallId,
        Outcome = result.Exception is null ? OutcomeOf(NodeOf(result.Result)) : ToolCallOutcome.Failed
    };

    public static ToolCallStep Result(FunctionResultContent result)
    {
        if (result.Exception is { } exception)
        {
            return new ToolCallStep
            {
                CallId = result.CallId,
                Result = Cut(exception.Message, MaxTextLength),
                Outcome = ToolCallOutcome.Failed
            };
        }

        var node = NodeOf(result.Result);
        return new ToolCallStep
        {
            CallId = result.CallId,
            Result = Shape(node) ?? "",
            Outcome = OutcomeOf(node)
        };
    }

    public static string Reasoning(string text) => Cut(text, MaxReasoningLength);

    // A string that is itself JSON (a tool that answers JSON text) is read as that JSON.
    private static JsonNode? NodeOf(object? result)
    {
        var node = Unwrapped(result switch
        {
            null => null,
            JsonNode n => n.DeepClone(),
            _ => JsonSerializer.SerializeToNode(result, AIJsonUtilities.DefaultOptions)
        });
        if (node is JsonValue value && value.TryGetValue<string>(out var text)
            && text.TrimStart() is ['{', ..] or ['[', ..])
        {
            try
            {
                return JsonNode.Parse(text) ?? node;
            }
            catch (JsonException)
            {
                return node;
            }
        }

        return node;
    }

    // An MCP tool answers in content parts: MEAI's own as it runs ({"$type":"text","text":…}), and as the
    // store kept them once read back ({"$type":"text","Text":…,"Annotations":null}). Either is its text, and
    // a picture or a file is named by its type, never carried.
    private static JsonNode? Unwrapped(JsonNode? node) => node switch
    {
        JsonObject part when PartOf(part) is { } text => JsonValue.Create(text),
        JsonArray parts when parts.Count > 0 && parts.All(p => p is JsonObject o && o.ContainsKey("$type"))
            => JsonValue.Create(string.Join("\n", parts.OfType<JsonObject>().Select(PartOf).OfType<string>())),
        _ => node
    };

    private static string? PartOf(JsonObject part)
    {
        if (part["$type"] is not JsonValue type || !type.TryGetValue<string>(out var kind))
        {
            return null;
        }

        string? fieldOf(string name) => part
            .FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value is JsonValue value
                                     && value.TryGetValue<string>(out var text)
            ? text
            : null;

        // A data part carries its type inside its data: URI rather than beside it.
        var media = fieldOf("mediaType")
                    ?? (fieldOf("uri") is ['d', 'a', 't', 'a', ':', ..] uri && uri.IndexOfAny([';', ',']) is var end and > 5
                        ? uri[5..end]
                        : null);
        return kind == "text" ? fieldOf("text") ?? "" : $"[{media ?? kind}]";
    }

    private static ToolCallOutcome OutcomeOf(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) && ApprovalRejection.Declined(text)
            => ToolCallOutcome.Declined,
        JsonObject envelope when envelope["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var fine) && !fine
            => ToolCallOutcome.Failed,
        _ => ToolCallOutcome.Done
    };

    // Text stays text; anything else stays JSON, tightened step by step — fewer items of each list, shorter
    // strings — until it fits, and cut at the ceiling only when even the tightest does not.
    private static readonly (int Items, int Chars)[] _tightenings = [(int.MaxValue, MaxStringLength), (50, 1000), (20, 400), (8, 160)];

    private static string? Shape(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return Cut(text, MaxTextLength);
        }

        var tightest = "";
        foreach (var (items, chars) in _tightenings)
        {
            tightest = Shortened(node.DeepClone(), items, chars).ToJsonString();
            if (tightest.Length <= MaxTextLength)
            {
                return tightest;
            }
        }

        return Cut(tightest, MaxTextLength);
    }

    private static JsonNode Shortened(JsonNode node, int items, int chars)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    obj[key] = obj[key] is { } child ? Shortened(child.DeepClone(), items, chars) : null;
                }

                return obj;
            case JsonArray array:
                var kept = array.Take(items).Select(child => child is null ? null : Shortened(child.DeepClone(), items, chars));
                return array.Count <= items
                    ? new JsonArray([.. kept])
                    : new JsonArray([.. kept, JsonValue.Create($"… {array.Count - items:N0} more items")]);
            case JsonValue value when value.TryGetValue<string>(out var text) && text.Length > chars:
                return JsonValue.Create(Cut(text, chars));
            default:
                return node;
        }
    }

    private static string Cut(string text, int max) =>
        text.Length <= max ? text : $"{text[..max]}… [{text.Length - max:N0} more characters]";
}