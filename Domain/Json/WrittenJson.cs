using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Domain.Json;

// JSON somebody else wrote: an agent's file, a model's answer, what a page sends. The parser takes half of a
// character (HalfCharacters) and throws only where that string is read, and no JsonException then. Read here it
// is refused with the rest that is no JSON, in one JsonException that says what is wrong and where.
public static class WrittenJson
{
    // A field given twice is refused by name: whichever was meant, the other would be dropped unsaid.
    public static JsonDocumentOptions EachFieldOnce { get; } = new() { AllowDuplicateProperties = false };

    public static JsonDocument Document(string json, JsonDocumentOptions options = default) =>
        JsonDocument.Parse(Whole(json), options);

    public static JsonNode? Node(string json, JsonDocumentOptions options = default) =>
        JsonNode.Parse(Whole(json), documentOptions: options);

    private static string Whole(string json)
    {
        if (HalfCharacters.First(json) is not var (half, index))
        {
            return json;
        }

        var before = json.AsSpan(0, index);
        var line = before.Count('\n');
        throw new JsonException(
            $"{half} on line {line + 1} is half of a character, as a string cut through an emoji has: write it whole or leave it out.",
            path: null, line, Encoding.UTF8.GetByteCount(before[(before.LastIndexOf('\n') + 1)..]));
    }
}