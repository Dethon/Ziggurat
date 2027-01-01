namespace Domain.DTOs.FileSystem;

// Which of what is in a directory a move takes: what matches any of these patterns, where there are some, and what this
// condition is true of, where there is one: what would follow WHERE in a statement on the mount's MoveTable.
public sealed record MoveSelection(IReadOnlyList<string> Patterns, string? Where);