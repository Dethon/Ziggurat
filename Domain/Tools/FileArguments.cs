using System.Text.Json;
using System.Text.Json.Nodes;

namespace Domain.Tools;

// Where in a call a tool server is named files, and the mount of its own they have to be on: what the server can
// declare over the wire in the tool's own `_meta`, as it does its footprint.
//
//   "files": { "mount": "/web", "argument": "value", "when": { "action": "upload" }, "list": "steps" }
//
// `argument` holds paths, one a line, in a call whose own arguments are as `when` says, and in each entry of
// `list` that is. A server reaches no mount but its own, so whoever holds them all brings the file there
// (BroughtFiles). A shape this cannot read declares nothing.
public sealed record FileArguments(string Mount, string Argument, IReadOnlyDictionary<string, string> When, string? List)
{
    public const string MetaKey = "files";

    public static FileArguments? Parse(JsonNode? declared) =>
        declared is JsonObject shape
        && Text(shape["mount"]) is { Length: > 0 } mount
        && Text(shape["argument"]) is { Length: > 0 } argument
        && shape["when"] is null or JsonObject
        && (shape["list"] is null || Text(shape["list"]) is not null)
            ? new FileArguments(
                mount, argument,
                (shape["when"] as JsonObject ?? []).ToDictionary(field => field.Key, field => Text(field.Value) ?? ""),
                Text(shape["list"]))
            : null;

    // Every path the call names, each once, in the order it names them.
    public IReadOnlyList<string> Named(IReadOnlyDictionary<string, object?> call) =>
        [.. Naming(call).SelectMany(Lines).Distinct(StringComparer.Ordinal)];

    // The call as it would have been written with each path spelled as `spelled` gives it; every other
    // argument is the one it carried.
    public IReadOnlyDictionary<string, object?> Respelled(
        IReadOnlyDictionary<string, object?> call, Func<string, string> spelled)
    {
        string written(string paths) => string.Join('\n', Lines(paths).Select(spelled));

        var respelled = call.ToDictionary(argument => argument.Key, argument => argument.Value);
        if (Names(name => CallArguments.Text(call, name)) is { } own)
        {
            respelled[Argument] = written(own);
        }

        if (List is not null && Entries(call) is { } entries)
        {
            entries.OfType<JsonObject>()
                .Select(entry => (Entry: entry, Paths: Names(name => Text(Field(entry, name)?.Value))))
                .Where(named => named.Paths is not null)
                .ToList()
                .ForEach(named => named.Entry[Field(named.Entry, Argument)!.Value.Key] = written(named.Paths!));
            respelled[List] = JsonSerializer.SerializeToElement(entries);
        }

        return respelled;
    }

    private IEnumerable<string> Naming(IReadOnlyDictionary<string, object?> call) =>
        new[] { Names(name => CallArguments.Text(call, name)) }
            .Concat((Entries(call) ?? []).OfType<JsonObject>().Select(entry => Names(name => Text(Field(entry, name)?.Value))))
            .OfType<string>();

    private string? Names(Func<string, string?> field) =>
        When.All(condition => string.Equals(field(condition.Key), condition.Value, StringComparison.OrdinalIgnoreCase))
            ? field(Argument)
            : null;

    // A copy: the call's own arguments are what its history and its approval show, and stay as written.
    private JsonArray? Entries(IReadOnlyDictionary<string, object?> call) =>
        List is not null && call.TryGetValue(List, out var entries) && entries is not (null or string)
            ? JsonSerializer.SerializeToNode(entries) as JsonArray
            : null;

    // By its name in whatever case the model wrote it, as the server binds it.
    private static KeyValuePair<string, JsonNode?>? Field(JsonObject entry, string name) =>
        entry.Where(field => string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
            .Select(field => (KeyValuePair<string, JsonNode?>?)field)
            .FirstOrDefault();

    private static string[] Lines(string paths) =>
        paths.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}