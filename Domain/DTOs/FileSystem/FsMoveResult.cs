namespace Domain.DTOs.FileSystem;

public sealed record FsMoveResult
{
    public required string Status { get; init; }
    public required string Message { get; init; }
    public required string Source { get; init; }
    public required string Destination { get; init; }

    // What more there is to know of it: how it is undone, where the mount can.
    public string? Note { get; init; }
}