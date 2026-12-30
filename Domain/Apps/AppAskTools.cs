using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.Json;
using Domain.Tools;

namespace Domain.Apps;

// An ask's page tools on the page's side of the wire. An ask naming some (AppAskRequest.Tools) is answered 200 with
// an AppAskCall as often as its model calls one, each carried out by the page and answered at AppAsks.ResultPath with
// an AppAskToolAnswer, whose own answer is the next call or, once the turn ends, what any ask is answered with. The
// turn waits on the page meanwhile, so the page says when it gives up (AppAsks.StopPath, an AppAskStop).
public sealed record AppAskCall
{
    public required string Conversation { get; init; }

    // The ask, as its later legs name it.
    public required string Turn { get; init; }

    public required AppAskCalled Call { get; init; }
}

public sealed record AppAskCalled(string Id, string Name, JsonElement Arguments);

// What the page answers a call with: the text its model reads, a result's or a failure's.
public sealed record AppAskToolAnswer(string Turn, string Call, string Text)
{
    private const string TurnField = "turn";
    private const string CallField = "call";
    private const string ResultField = "result";
    private const string ErrorField = "error";

    public const string Shape =
        "A tool's answer is one JSON object, {\"turn\": \"...\", \"call\": \"...\", \"result\": ...} or, where it failed, "
        + "\"error\": \"...\" in the result's place";

    // Null for any other shape. A string is what the model reads as it is; anything else, its JSON.
    public static AppAskToolAnswer? Parse(ReadOnlySpan<byte> body) => AskFields.Object(body) is { } said
        && AskFields.Problem(said, "", [TurnField, CallField, ResultField, ErrorField], "") is null
        && AskFields.Text(said, TurnField) is { } turn && AskFields.Text(said, CallField) is { } call
            ? (AskFields.Find(said, ResultField), AskFields.Find(said, ErrorField)) switch
            {
                ({ } result, null) => new AppAskToolAnswer(turn, call,
                    result.ValueKind == JsonValueKind.String ? result.GetString()! : result.GetRawText()),
                (null, { ValueKind: JsonValueKind.String } error) => new AppAskToolAnswer(turn, call,
                    ToolError.Result(ToolError.Codes.InternalError, error.GetString()!,
                        "The app's page failed at this call. Call it otherwise, or answer without it.").ToNode().ToJsonString()),
                _ => null
            }
            : null;
}

public static class AppAskStop
{
    // The ask the page gives up on, or null where the body names none.
    public static string? Parse(ReadOnlySpan<byte> body) => AskFields.Object(body) is { } said ? AskFields.Text(said, "turn") : null;
}

// The tools an ask's page offers, `tools` on the ask: each a name, what it does and its arguments' JSON schema.
internal static class AppAskTools
{
    private const string NameField = "name";
    private const string DescriptionField = "description";
    private const string ParametersField = "parameters";

    private const string Shape = " It is {\"name\": \"...\", \"description\": \"...\", \"parameters\": {\"type\": \"object\", ...}}.";

    private static readonly JsonElement _noArguments =
        JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement;

    internal static AppAskToolsRead Read(JsonElement? field, int maxTools, int maxBytes)
    {
        if (field is null or { ValueKind: JsonValueKind.Null })
        {
            return new AppAskToolsRead.Read([]);
        }

        if (field.Value.ValueKind != JsonValueKind.Array)
        {
            return new AppAskToolsRead.Refused("An ask's tools must be a list, or null for none.");
        }

        if (field.Value.GetArrayLength() > maxTools)
        {
            return new AppAskToolsRead.Refused($"An ask offers at most {maxTools} tools.");
        }

        var bytes = Encoding.UTF8.GetByteCount(field.Value.GetRawText());
        if (bytes > maxBytes)
        {
            return new AppAskToolsRead.Refused(
                $"An ask's tools are {bytes} bytes, over the {maxBytes} bytes they may be together: say less of each.");
        }

        var tools = field.Value.EnumerateArray().ToList();
        if (tools.Select(Problem).OfType<string>().FirstOrDefault() is { } problem)
        {
            return new AppAskToolsRead.Refused(problem);
        }

        var read = tools.Select(tool => new PageTool
        {
            Name = AskFields.Text(tool, NameField)!,
            Description = AskFields.Text(tool, DescriptionField)!,
            Parameters = AskFields.Find(tool, ParametersField) is { ValueKind: JsonValueKind.Object } parameters
                ? parameters.Clone()
                : _noArguments
        }).ToList();
        return read.GroupBy(tool => tool.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { Key: var twice }
            ? new AppAskToolsRead.Refused($"An ask names the tool '{twice}' twice.")
            : new AppAskToolsRead.Read(read);
    }

    // Only what would refuse the request before any model reads it is judged here, as of an ask's schema.
    private static string? Problem(JsonElement tool)
    {
        if (tool.ValueKind != JsonValueKind.Object)
        {
            return $"An ask's tool must be an object.{Shape}";
        }

        if (AskFields.Problem(tool, "An ask's tool", [NameField, DescriptionField, ParametersField], Shape) is { } shape)
        {
            return shape;
        }

        if (AskFields.Text(tool, NameField) is not { Length: > 0 and <= PageTool.MaxNameLength } name || !AppAskSchema.IsName(name))
        {
            return $"An ask's tool name is 1 to {PageTool.MaxNameLength} letters, digits, _ and -.";
        }

        if (string.IsNullOrWhiteSpace(AskFields.Text(tool, DescriptionField)))
        {
            return $"The tool '{name}' has no description: say what it does and when to call it.";
        }

        return AskFields.Find(tool, ParametersField) switch
        {
            null or { ValueKind: JsonValueKind.Null } => null,
            { ValueKind: JsonValueKind.Object } parameters when AskFields.Text(parameters, "type") == "object" => null,
            _ => $"The tool '{name}' has parameters that are no JSON schema of an object: {{\"type\": \"object\", ...}}."
        };
    }
}

internal abstract record AppAskToolsRead
{
    public sealed record Read(IReadOnlyList<PageTool> Tools) : AppAskToolsRead;

    public sealed record Refused(string Problem) : AppAskToolsRead;
}