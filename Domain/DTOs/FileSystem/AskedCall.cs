namespace Domain.DTOs.FileSystem;

// A call its person is asked about each time (AskedEachTimePaths), as its mount would be handed it: the operation by its
// name on the wire (FileSystemOperations), and what it says.
public sealed record AskedCall(string Operation, string Path, string? Command = null)
{
    public const string Exec = "fs_exec";
}