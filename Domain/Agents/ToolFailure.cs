using System.Text.Json.Nodes;
using Domain.Tools;

namespace Domain.Agents;

// Why a tool's call failed. That it came with a hint is said and the hint is not: it may hold what a file does,
// and an operator reads these for every household.
public sealed record ToolFailure(string? Code, string? Message, bool Hinted)
{
    internal static ToolFailure? Of(JsonNode? answer) =>
        ToolErrorResult.IsErrorEnvelope(answer)
            ? new ToolFailure(StringOf(answer!, "errorCode"), StringOf(answer!, "message"), StringOf(answer!, "hint") is { Length: > 0 })
            : null;

    private static string? StringOf(JsonNode envelope, string field) =>
        envelope[field] is JsonValue said && said.TryGetValue<string>(out var text) ? text : null;
}