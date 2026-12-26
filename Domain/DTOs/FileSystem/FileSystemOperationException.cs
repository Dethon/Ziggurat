using Domain.Tools;

namespace Domain.DTOs.FileSystem;

// The envelope of a refusal where there is no FsResult to return it in: a file's bytes as the agent
// streams them (IFileSystemBackend's chunks), and a mount refusing the caller before it has answered a
// view of itself (FileSystemBackendBase.For). A backend that knows exactly why it refused — denied path,
// read-only mount, wrong file type — keeps its code, so a permanent refusal is not relabelled as
// retryable by whoever catches it.
//
// It is an IOException, so anything catching a failure to read or write catches this one.
public sealed class FileSystemOperationException(ToolErrorResult error) : IOException(error.Message)
{
    public ToolErrorResult Error { get; } = error;
}