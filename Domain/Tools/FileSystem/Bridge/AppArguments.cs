using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;

namespace Domain.Tools.FileSystem.Bridge;

// A built app's arguments, read by the names the tool takes them (a run's by AppReads.RunArguments). One
// missing or of the wrong type is an ArgumentException, the caller's invalid argument, so AppRead and
// AppWrite tell it from a fault past the arguments.
internal static class AppArguments
{
    public static string Required(JsonObject arguments, string name) =>
        Text(arguments, name) ?? throw new ArgumentException($"{name} is required.");

    public static string? Text(JsonObject arguments, string name) => Value<string>(arguments, name);

    public static int? Number(JsonObject arguments, string name) =>
        arguments[name] is null ? null : Value<int>(arguments, name);

    public static bool? Flag(JsonObject arguments, string name) =>
        arguments[name] is null ? null : Value<bool>(arguments, name);

    // A list of words, each a string; none given is none.
    public static IReadOnlyList<string> Words(JsonObject arguments, string name) =>
        arguments[name] switch
        {
            null => [],
            JsonArray words when words.All(w => w is JsonValue value && value.TryGetValue<string>(out _)) =>
                [.. words.Select(w => w!.GetValue<string>())],
            _ => throw new ArgumentException($"{name} is a list of strings, each one word as the action takes it.")
        };

    // The text edit tool's edits, each an object of its own names: oldString and newString, strings, and
    // replaceAll, a flag. An empty list is the tool's to refuse.
    public static IReadOnlyList<TextEdit> Edits(JsonObject arguments, string name) =>
        arguments[name] is JsonArray edits
            ? [.. edits.Select(edit => edit is JsonObject fields
                ? new TextEdit(Required(fields, "oldString"), Required(fields, "newString"), Flag(fields, "replaceAll") ?? false)
                : throw new ArgumentException($"{name} is a list of {{ oldString, newString, replaceAll }} objects."))]
            : throw new ArgumentException($"{name} is required: a list of {{ oldString, newString, replaceAll }} objects.");

    private static T? Value<T>(JsonObject arguments, string name)
    {
        try
        {
            return arguments[name] is { } node ? node.GetValue<T>() : default;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new ArgumentException($"{name}: {ex.Message}", ex);
        }
    }
}

// What a read and a write refuse alike.
internal static class AppRefusals
{
    public static ToolErrorResult NoOperation(string operation) => ToolError.PermissionDenied(
        $"{operation} is neither a read nor a write a built app makes.",
        $"Read with one of: {string.Join(", ", AppReads.Operations.Reads)}; write with one of: {string.Join(", ", AppReads.Operations.Writes)}.");

    // A mount the app may use that is not there while a household server is offline is that server's, as
    // likely as not: which mount point a server publishes is known only once it is reached, so the call is
    // unavailable rather than missing, and worth asking again. Null where it is no such mount.
    public static ToolErrorResult? Unmounted(VfsCall call, string path, IReadOnlyList<string> offline, string again) =>
        call.MountPointOf(path) is null && offline.Count > 0
            ? CapabilityError.For(CapabilityState.Unavailable,
                $"{MountPointNamed(path)} is not mounted while the household's {string.Join(", ", offline)} {(offline.Count == 1 ? "is" : "are")} offline.",
                again)
            : null;

    // The mount point a path names, by its first segment, for a path nothing is mounted at.
    public static string MountPointNamed(string path) => "/" + path.Trim('/').Split('/')[0];
}