using System.Text.Json;

namespace McpServerApps.Store;

// A list the server keeps in one file beside an app's repository: read and rewritten whole, and put in
// place in one step, so what is there is always a whole one. Whoever changes one does so one change at a
// time. An app deleted meanwhile is never made again: its directory is the server's alone to make.
internal static class KeptList
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    // None yet is none; null is the app gone.
    public static async Task<IReadOnlyList<T>?> ReadAsync<T>(string file, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            return await JsonSerializer.DeserializeAsync<List<T>>(stream, _json, ct) ?? [];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    // False when the app is gone.
    public static async Task<bool> WriteAsync<T>(string file, IEnumerable<T> kept, CancellationToken ct)
    {
        var temp = file + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(kept, _json), ct);
            File.Move(temp, file, overwrite: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}