namespace Domain.DTOs.FileSystem;

// What a mount that moves many by itself answers, as one change: how many went, how many did not, and in Note whatever
// else there is to know of it (how many more match, how it is undone).
public sealed record FsMoveMatchingResult
{
    public required int Moved { get; init; }
    public required int Failed { get; init; }
    public string? Note { get; init; }
}