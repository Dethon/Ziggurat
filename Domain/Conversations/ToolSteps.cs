using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs.WebChat;
using Domain.Tools.Ask;
using Domain.Tools.Todo;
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

    // A to-do list is bounded by its own rule (TodoList) and drawn as what it is, so it goes whole: cut as any
    // long list is, the page would count items that are not there.
    public static ToolCallStep Call(FunctionCallContent call) => new()
    {
        CallId = call.CallId,
        Name = call.Name,
        Arguments = TodoList.WrittenBy(call) is { } todos
            ? new JsonObject { [TodoTools.TodosParameter] = todos.ToJson() }.ToJsonString()
            : Shape(JsonSerializer.SerializeToNode(call.Arguments ?? new Dictionary<string, object?>(),
                AIJsonUtilities.DefaultOptions)!)
    };

    // A call as its group draws it folded, its detail left out until the group is opened. The model's question
    // to the person keeps its own, which the words before it are read against (AskedQuestion), and a to-do list
    // its items, which the page shows with every group folded.
    public static ToolCallStep CallOutline(FunctionCallContent call) =>
        call.Name == AskPersonTool.Callable || call.Name == TodoTools.Write
            ? Call(call)
            : new ToolCallStep { CallId = call.CallId, Name = call.Name };

    public static ToolCallStep ResultOutline(FunctionResultContent result) => new()
    {
        CallId = result.CallId,
        Outcome = result.Exception is null ? OutcomeOf(ToolResult.Of(result)) : ToolCallOutcome.Failed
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

        var answer = ToolResult.Of(result);
        return new ToolCallStep
        {
            CallId = result.CallId,
            Result = answer.Json is { } json ? Shape(json) : Cut(answer.Text, MaxTextLength),
            Outcome = OutcomeOf(answer)
        };
    }

    // mcp__timers__timer_set is timer_set to a person.
    public static string BareName(string name) =>
        name.LastIndexOf("__", StringComparison.Ordinal) is var at and >= 0 ? name[(at + 2)..] : name;

    public static string Reasoning(string text) => Cut(text, MaxReasoningLength);

    private static ToolCallOutcome OutcomeOf(ToolResult answer) =>
        ApprovalRejection.Declined(answer.Text) ? ToolCallOutcome.Declined
        : answer.Failure is not null ? ToolCallOutcome.Failed
        : ToolCallOutcome.Done;

    // JSON stays JSON, tightened step by step — fewer items of each list, shorter strings — until it fits, and
    // cut at the ceiling only when even the tightest does not.
    private static readonly (int Items, int Chars)[] _tightenings = [(int.MaxValue, MaxStringLength), (50, 1000), (20, 400), (8, 160)];

    private static string Shape(JsonNode node)
    {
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

    public static string Cut(string text, int max) =>
        text.Length <= max ? text : $"{text[..max]}… [{text.Length - max:N0} more characters]";
}