using Domain.DTOs;
using Domain.DTOs.FileSystem;

namespace Domain.Contracts;

// A mount as the agent holds it: the operations a server serves (FileSystemBackendBase) with the wire between them,
// and a file's bytes as a stream, whatever the size of the parts the wire carries them in.
public interface IFileSystemBackend
{
    string FilesystemName { get; }

    Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct);
    Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct);
    Task<FsResult<FsCreateResult>> CreateAsync(string path, string content, bool overwrite, bool createDirectories, CancellationToken ct);

    // An empty directory, with those above it that are not there. Refused by a mount whose directories are only what its
    // files are in, and where something is there already.
    Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct);

    Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct);
    Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct);
    Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path, string? directoryPath, string? filePattern,
        int maxResults, int contextLines, VfsTextSearchOutputMode outputMode, CancellationToken ct);
    Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct);

    // What matches in a directory, into another, as one change: of a mount that has a MoveTable, and refused by any other,
    // which MatchingMove lists and moves one by one.
    Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
        string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct);

    Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct);
    Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct);

    Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct);

    Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
        bool overwrite, bool createDirectories, CancellationToken ct);

    // May this path leave the mount? Asked before a cross-mount move streams anything, because such
    // a move never calls MoveAsync — it copies the bytes to the other mount and deletes the source,
    // so a refusal that lives in MoveAsync would never run. An ok payload allows it; an error
    // envelope refuses it and says why.
    Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct);

    // What a call the mount has its person asked about each time would do. Asked before they are.
    Task<FsResult<FsPreviewResult>> PreviewAsync(AskedCall call, CancellationToken ct);

    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct);

    // The same bytes from `offset` on, for a reader that needs a part of a file that may be a large one.
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksFromAsync(string path, long offset, CancellationToken ct);

    Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct);
}