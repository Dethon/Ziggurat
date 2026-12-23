using System.Text.Json;
using System.Text.Json.Nodes;

namespace Domain.DTOs.FileSystem;

// What file_read answers for an audio file: the video envelope without the stills, a stretch of the file
// made small (MP3, mono, a low bitrate) and its window in seconds of the file. Told from a video read by
// its media type, which is the file's; a shown read names its window, as a video's must.
public sealed record FsAudioReadResult
{
    public required string FilePath { get; init; }
    public required string MediaType { get; init; }
    public long? SizeBytes { get; init; }
    public double? DurationSeconds { get; init; }
    public double? FromSeconds { get; init; }
    public double? ToSeconds { get; init; }
    public required bool Shown { get; init; }
    public string? Note { get; init; }
    public long? ClipBytes { get; init; }

    // What another model heard in the stretch and wrote down, where the turn's own was not played it: then
    // nothing is Shown and this is the whole of the answer.
    public string? Heard { get; init; }

    public static FsAudioReadResult? TryRead(object? result)
    {
        try
        {
            var node = result as JsonNode ?? JsonSerializer.SerializeToNode(result);
            return node?.Deserialize<FsAudioReadResult>(FsResultContract.ValidationOptions) is { } read
                   && read.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                   && (!read.Shown || read is { FromSeconds: not null, ToSeconds: not null })
                ? read
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }
}