using System.Text;
using System.Text.Json;

namespace Domain.Apps;

// What runs of a built app while it is closed: the script, by its path from the repository's root (never
// served for it), and how often it runs for each person who turned the app's notifications on. Its shape
// is judged with the manifest, the file itself at publish and at each run (ReadScript).
public sealed record AppBackground(string Script, int EveryMinutes)
{
    public const string Field = "background";

    // As often as a run is worth its cost (each builds what it reads the household through), and a day.
    public const int MinMinutes = 5;
    public const int MaxMinutes = 1440;

    public static readonly IReadOnlyList<string> Fields = ["script", "everyMinutes"];

    // The manifest's background, or null with none given or with the problems it adds.
    public static AppBackground? Parse(JsonElement manifest, List<string> problems)
    {
        if (!manifest.TryGetProperty(Field, out var given) || given.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (given.ValueKind != JsonValueKind.Object)
        {
            problems.Add($"{Field} must be an object: {{ \"script\": \"background.js\", \"everyMinutes\": 15 }}.");
            return null;
        }

        var before = problems.Count;
        problems.AddRange(given.EnumerateObject()
            .Where(p => !Fields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"unknown field '{Field}.{p.Name}': {Field} takes {string.Join(" and ", Fields)}."));
        var script = readScript(given, problems);
        var minutes = readMinutes(given, problems);
        return problems.Count == before ? new AppBackground(script!, minutes!.Value) : null;

        static string? readScript(JsonElement given, List<string> problems)
        {
            if (!given.TryGetProperty("script", out var value) || value.ValueKind == JsonValueKind.Null)
            {
                problems.Add($"{Field}.script is required: the path of a .js file of the repository, such as background.js.");
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                problems.Add($"{Field}.script must be a string.");
                return null;
            }

            var path = value.GetString()!;
            if (!AppManifest.IsRepositoryFile(path, ".js"))
            {
                problems.Add($"{Field}.script '{path}' must be the path of a .js file of the repository, from its root, such as "
                             + "background.js: never starting with /, never climbing out with .., never under node_modules or .git.");
            }

            return path;
        }

        static int? readMinutes(JsonElement given, List<string> problems)
        {
            if (!given.TryGetProperty("everyMinutes", out var value) || value.ValueKind == JsonValueKind.Null)
            {
                problems.Add($"{Field}.everyMinutes is required: a whole number of minutes, {MinMinutes} to {MaxMinutes}.");
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var minutes) && minutes is >= MinMinutes and <= MaxMinutes)
            {
                return minutes;
            }

            problems.Add($"{Field}.everyMinutes must be a whole number of minutes, {MinMinutes} to {MaxMinutes}.");
            return null;
        }
    }

    // The script's text from its file (its first limit + 1 bytes), or why it is none: what a publish
    // refuses and a run does not run.
    public static AppScriptRead ReadScript(string path, byte[]? file, int limit)
    {
        if (file is null)
        {
            return new AppScriptRead.Refused($"the background script {path} is not a file of the app.");
        }

        if (file.Length > limit)
        {
            return new AppScriptRead.Refused($"the background script {path} is over the {limit} bytes one may be.");
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(file);
        }
        catch (ArgumentException)
        {
            return new AppScriptRead.Refused($"the background script {path} is not UTF-8 text.");
        }

        return string.IsNullOrWhiteSpace(text)
            ? new AppScriptRead.Refused($"the background script {path} is empty.")
            : new AppScriptRead.Read(text);
    }
}

public abstract record AppScriptRead
{
    public sealed record Read(string Text) : AppScriptRead;

    public sealed record Refused(string Problem) : AppScriptRead;
}