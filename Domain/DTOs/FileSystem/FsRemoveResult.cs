namespace Domain.DTOs.FileSystem;

public sealed record FsRemoveResult
{
    public required string Status { get; init; }
    public required string Message { get; init; }
    public required string OriginalPath { get; init; }
    public required string TrashPath { get; init; }

    // What more there is to know of it: how it is undone, where the mount can.
    public string? Note { get; init; }
}