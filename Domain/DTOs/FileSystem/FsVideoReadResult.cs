using System.Text.Json;
using System.Text.Json.Nodes;

namespace Domain.DTOs.FileSystem;

// What file_read answers for a video: an envelope, never the bytes, like an image's (ADR 0029). A shape
// of its own rather than the image's widened: it claims a length and a window an image has not, and
// the image envelope's strictness is what keeps a result carrying a path from passing for a read.
//
// The video shown is a stretch made small (H.264, a few hundred lines, its sound kept small), never the
// file as it is; the window is in seconds of the file. Clip and stills name what the send weighs and
// fetches: the clip for a model that watches video, the stills for one that only sees pictures.
public sealed record FsVideoReadResult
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
    public int? Stills { get; init; }
    public long? StillBytes { get; init; }

    // When each still is, in seconds of the file and in their order.
    public IReadOnlyList<double>? StillSeconds { get; init; }

    // The stretch's sound apart from its picture, where it was asked for: played beside the stills, or what
    // another model heard in it and wrote down.
    public long? SoundBytes { get; init; }
    public string? Heard { get; init; }

    // An image envelope's fields are a subset of these, so a shown read must name its window too, or a
    // shown picture would pass for a video; an audio read's are too, and is told apart by its media type.
    public static FsVideoReadResult? TryRead(object? result)
    {
        try
        {
            var node = result as JsonNode ?? JsonSerializer.SerializeToNode(result);
            return node?.Deserialize<FsVideoReadResult>(FsResultContract.ValidationOptions) is { } read
                   && read.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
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