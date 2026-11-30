using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;

namespace Domain.Tools.FileSystem.Bridge;

// A built app's arguments, read by the names the tool takes them (AppCalls.Arguments). One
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
        AppCalls.Words(arguments[name]) ?? throw new ArgumentException($"{name} is a list of strings, each one word as the action takes it.");

    // The text edit tool's edits, each an object of its own names: oldString and newString, strings, and
    // replaceAll, a flag. An empty list is the tool's to refuse.
    public static IReadOnlyList<TextEdit> Edits(JsonObject arguments, string name) =>
        arguments[name] is JsonArray edits
            ? [.. edits.Select(edit => edit is JsonObject fields
                ? new TextEdit(Required(fields, AppCalls.Arguments.OldString), Required(fields, AppCalls.Arguments.NewString),
                    Flag(fields, AppCalls.Arguments.ReplaceAll) ?? false)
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