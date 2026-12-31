namespace Domain.DTOs.FileSystem;

// A call its person is asked about each time (AskedEachTimePaths), as its mount would be handed it: the operation by its
// name on the wire (FileSystemOperations), and what it says. Of a move or a copy, Path is the end this mount is asked
// about, and nothing more is said.
public sealed record AskedCall(string Operation, string Path)
{
    public string? Command { get; init; }
    public string? Content { get; init; }
    public bool Overwrite { get; init; }
    public IReadOnlyList<TextEdit>? Edits { get; init; }

    // It quotes what is somebody's own.
    public override string ToString() => $"{nameof(AskedCall)} {{ Operation = {Operation} }}";
}