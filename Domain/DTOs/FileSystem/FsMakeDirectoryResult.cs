namespace Domain.DTOs.FileSystem;

public sealed record FsMakeDirectoryResult
{
    public required string Status { get; init; }
    public required string Path { get; init; }
    public string? Note { get; init; }
}