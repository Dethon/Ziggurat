using System.Text;
using System.Text.Json;
using McpServerApps.Background;

namespace McpServerApps.Store;

// What an app may have kept for a person, as its JSON's text: what its script remembers and what they pick.
internal static class KeptJson
{
    // Deeper is refused: what it is answered inside is deeper still.
    private static readonly JsonDocumentOptions _takes = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    // One JSON value of at most that many bytes, which can be read back (HalfCharacters).
    public static bool IsOne(string json, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(json) > maxBytes || HalfCharacters.In(json))
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(json, _takes);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}