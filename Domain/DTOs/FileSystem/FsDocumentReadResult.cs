using System.Text.Json;
using System.Text.Json.Nodes;

namespace Domain.DTOs.FileSystem;

// What file_read answers for a PDF: the file itself goes to the model whole, as it is, so the envelope
// names only its size and its pages — what bounds it, and what it is weighed by in a request. Told from
// the other reads by its media type; a shown read names its pages.
public sealed record FsDocumentReadResult
{
    public required string FilePath { get; init; }
    public required string MediaType { get; init; }
    public long? SizeBytes { get; init; }
    public int? Pages { get; init; }
    public required bool Shown { get; init; }
    public string? Note { get; init; }

    public static FsDocumentReadResult? TryRead(object? result)
    {
        try
        {
            var node = result as JsonNode ?? JsonSerializer.SerializeToNode(result);
            return node?.Deserialize<FsDocumentReadResult>(FsResultContract.ValidationOptions) is { } read
                   && read.MediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
                   && (!read.Shown || read.Pages is not null)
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