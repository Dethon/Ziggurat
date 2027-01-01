using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.FileSystem;

// A filesystem written as a server writes one, held as the agent holds a server's (McpFileSystemBackend) with no wire
// between the two: the operations as it answers them, and its bytes streamed over the ranged pair in the wire's own
// parts. What the agent itself serves a session is held so (ConversationFileSystem), and any server's in a test.
public class InProcessMount(FileSystemBackendBase served) : IFileSystemBackend
{
    private const int PartBytes = 256 * 1024;

    public string FilesystemName => served.FilesystemName;

    public Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        served.ReadAsync(path, offset, limit, ct);

    public Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) => served.InfoAsync(path, ct);

    public Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct) =>
        served.CreateAsync(path, content, overwrite, createDirectories, ct);

    public Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct) => served.MakeDirectoryAsync(path, ct);

    public Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct) =>
        served.EditAsync(path, edits, ct);

    public Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        served.GlobAsync(basePath, pattern, ct);

    public Task<FsResult<FsSearchResult>> SearchAsync(
        string query, bool regex, string? path, string? directoryPath, string? filePattern,
        int maxResults, int contextLines, VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
        served.SearchAsync(query, regex, path, directoryPath, filePattern, maxResults, contextLines, outputMode, ct);

    public Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
        served.MoveAsync(sourcePath, destinationPath, overwrite, createDirectories, ct);

    public Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
        string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct) =>
        served.MoveMatchingAsync(sourcePath, destinationPath, which, createDirectories, ct);

    public Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) => served.DeleteAsync(path, ct);

    public Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
        served.ExecAsync(path, command, timeoutSeconds, ct);

    public Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
        served.QueryAsync(path, sql, maxRows, ct);

    public Task<FsResult<FsCopyResult>> CopyAsync(
        string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
        served.CopyAsync(sourcePath, destinationPath, overwrite, createDirectories, ct);

    public Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
        served.MoveOutCheckAsync(path, ct);

    public Task<FsResult<FsPreviewResult>> PreviewAsync(AskedCall call, CancellationToken ct) => served.PreviewAsync(call, ct);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct) =>
        ReadChunksFromAsync(path, 0, ct);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksFromAsync(
        string path, long offset, [EnumeratorCancellation] CancellationToken ct)
    {
        Offers(nameof(served.ReadBlobAsync), FileSystemBackendBase.BlobReadOperation);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var part = Answered(await served.ReadBlobAsync(path, offset, PartBytes, ct));
            var bytes = Convert.FromBase64String(part.ContentBase64);
            if (bytes.Length > 0)
            {
                offset += bytes.Length;
                yield return bytes;
            }

            if (part.Eof || bytes.Length == 0)
            {
                yield break;
            }
        }
    }

    public async Task<long> WriteChunksAsync(
        string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        Offers(nameof(served.WriteBlobAsync), FileSystemBackendBase.BlobWriteOperation);
        long written = 0;
        await foreach (var part in BlobPart.OfAsync(path, chunks, overwrite, createDirectories, ct))
        {
            Answered(await served.WriteBlobAsync(part, ct));
            written = part.End;
        }

        return written;
    }

    // An operation the server never overrode is one it does not advertise, which the agent knows before asking.
    private void Offers(string method, string operation)
    {
        if (FileSystemOperations.SupportedBy(served.GetType()).All(o => o.MethodName != method))
        {
            throw new NotSupportedException(FileSystemBackendBase.UnsupportedMessage(FilesystemName, operation));
        }
    }

    private static T Answered<T>(FsResult<T> result) where T : class =>
        result.TryGetValue(out var value, out var error) ? value : throw new FileSystemOperationException(error);
}