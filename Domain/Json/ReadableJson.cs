using System.Text.Json.Nodes;

namespace Domain.Json;

// JSON laid out for whoever looks for words in it: a field a line, and a string as the lines it is, where JSON spells a
// whole file as one line that a search can only quote a piece of.
public static class ReadableJson
{
    public static string Of(JsonNode? node) => node switch
    {
        JsonObject { Count: > 0 } fields => string.Join('\n', fields.Select(field => Field(field.Key, field.Value))),
        JsonArray { Count: > 0 } items => string.Join('\n', items.Select(item => $"- {Indented(Of(item))}")),
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        null => "null",
        _ => node.ToJsonString()
    };

    private static string Field(string name, JsonNode? value) => (value, Of(value)) switch
    {
        (JsonObject { Count: > 0 } or JsonArray { Count: > 0 }, var inner) => $"{name}:\n  {Indented(inner)}",
        (_, var text) when text.Contains('\n') => $"{name}:\n{text}",
        (_, var text) => $"{name}: {text}"
    };

    private static string Indented(string text) => text.Replace("\n", "\n  ");
}