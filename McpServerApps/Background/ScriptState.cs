using System.Text;
using System.Text.Json;

namespace McpServerApps.Background;

// What one run reads and sets of what its app remembers. What it sets is its own, read back within the run;
// whether that is kept is whoever made the run's to say, once it has ended.
public sealed class ScriptState(Func<CancellationToken, Task<string?>> kept)
{
    // Deeper is refused: what it is answered inside is deeper still.
    private static readonly JsonDocumentOptions _takes = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    private volatile string? _set;

    // JSON, or null where this run set none.
    public string? Set => _set;

    // JSON, or null before any was kept.
    public async Task<string?> GetAsync(CancellationToken ct) => _set ?? await kept(ct);

    // False, and what was there stays, for what is not one JSON value of at most that many bytes,
    // or could not be read back (HalfCharacters).
    public bool TrySet(string? json, int maxBytes)
    {
        if (json is null || Encoding.UTF8.GetByteCount(json) > maxBytes || HalfCharacters.In(json))
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(json, _takes);
        }
        catch (JsonException)
        {
            return false;
        }

        _set = json;
        return true;
    }
}