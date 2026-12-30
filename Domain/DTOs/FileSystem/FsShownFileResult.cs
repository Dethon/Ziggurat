using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Domain.DTOs.FileSystem;

// What file_show answers: the file was put in front of the person, or why it was not. The model is
// shown nothing by it, which is why this is a shape of its own that no read's envelope parses: a read's
// `shown` means the bytes are about to reach the model, and the send would go looking for them.
public sealed record FsShownFileResult
{
    public required string FilePath { get; init; }
    public required string FileName { get; init; }
    public required string MediaType { get; init; }
    public long? SizeBytes { get; init; }

    public required bool ShownToPerson { get; init; }

    // A page a chat that draws visuals draws in the reply; one that draws none is sent it as the file.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Visual { get; init; }

    public string? Note { get; init; }

    // Strict, as every read envelope is, so no other tool's result passes for a shown file.
    public static FsShownFileResult? TryRead(JsonNode? result) => FsResultContract.Read<FsShownFileResult>(result);
}