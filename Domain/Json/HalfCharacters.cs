using System.Text.RegularExpressions;

namespace Domain.Json;

// JSON may spell half of a character: a string cut through an emoji is `\ud83c`, which JavaScript writes and
// takes, and which no string here holds, so reading it throws. So it is looked for in JSON's text, before any
// of it is read, one escape at a time: a backslash that is itself escaped spells nothing.
public static partial class HalfCharacters
{
    private const string Replacement = @"\ufffd";

    public static bool In(string json) => First(json) is not null;

    // The first of them as it is spelled, and where it is.
    public static (string Spelled, int Index)? First(string json) =>
        MayHold(json) && Escapes().Matches(json).FirstOrDefault(IsHalf) is { } half ? (half.Value, half.Index) : null;

    // The same JSON with the replacement character in place of each.
    public static string Replaced(string json) =>
        MayHold(json) ? Escapes().Replace(json, escape => IsHalf(escape) ? Replacement : escape.Value) : json;

    private static bool MayHold(string json) => json.Contains(@"\ud", StringComparison.OrdinalIgnoreCase);

    private static bool IsHalf(Match escape) => escape.Groups["half"].Success;

    [GeneratedRegex(@"\\(?:u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2}|(?<half>u[dD][89a-fA-F][0-9a-fA-F]{2})|.)",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Escapes();
}