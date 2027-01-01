using System.Text;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Domain.Tools.Text;

namespace Domain.Tools.FileSystem;

// A mount as a mocked call sees it (WriteMock): every read is the mount's own, every write judged and made nowhere.
// It implements the backend's interface directly, so an operation added to it is a compile error here until it is
// judged, never a write that slips through by a base class's default. It is no ICallerBoundBackend (it is made over
// a backend already bound to the caller) and no IBridgedExecBackend, so an exec under the mock never reaches a
// sandbox: the exec tool finds no shell to route to, and the command reaches this view's ExecAsync, which runs
// one action file by itself or nothing.
//
// A judged write answers as the mount's success would, in the mount's own coordinates as every backend answers
// (the tools put the caller's paths back); a refusal names the caller's virtual path.
internal sealed class MockedBackend(IFileSystemBackend inner, FileSystemMount? mount, string mountPoint, WriteMock mock)
    : IFileSystemBackend
{
    public string FilesystemName => inner.FilesystemName;

    public Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        inner.ReadAsync(path, offset, limit, ct);

    public Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) => inner.InfoAsync(path, ct);

    public Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        inner.GlobAsync(basePath, pattern, ct);

    public Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path, string? directoryPath,
        string? filePattern, int maxResults, int contextLines, VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
        inner.SearchAsync(query, regex, path, directoryPath, filePattern, maxResults, contextLines, outputMode, ct);

    public Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
        inner.QueryAsync(path, sql, maxRows, ct);

    // A question, never a write: a cross-mount move asks it before anything streams, as the real one does.
    public Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
        inner.MoveOutCheckAsync(path, ct);

    public Task<FsResult<FsPreviewResult>> PreviewAsync(AskedCall call, CancellationToken ct) => inner.PreviewAsync(call, ct);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct) =>
        inner.ReadChunksAsync(path, ct);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksFromAsync(string path, long offset, CancellationToken ct) =>
        inner.ReadChunksFromAsync(path, offset, ct);

    // Nothing there unless the create overwrites: a name another caller holds hidden is taken too.
    public async Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (Unoffered<FsCreateResult>(VfsTextCreateTool.Name) is { } unoffered)
        {
            return unoffered;
        }

        if (!(await WhatIsAtAsync(path, ct)).TryGetValue(out var there, out var unreadable))
        {
            return new FsResult<FsCreateResult>.Err(unreadable);
        }

        if (!overwrite && (there.Exists || there.Hidden))
        {
            return FsError.AlreadyExists<FsCreateResult>(TextCreateTool.AlreadyExistsMessage(Virtual(path)));
        }

        return Judged(new FsCreateResult
        {
            Status = "created",
            FilePath = path,
            Size = TextCreateTool.FormatFileSize(Encoding.UTF8.GetByteCount(content)),
            Lines = content.Split('\n').Length
        });
    }

    public async Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct) =>
        mount is { MakesDirectories: false }
            ? new FsResult<FsMakeDirectoryResult>.Err(FileSystemBackendBase.NoEmptyDirectories(FilesystemName))
            : !(await WhatIsAtAsync(path, ct)).TryGetValue(out var there, out var unreadable)
                ? new FsResult<FsMakeDirectoryResult>.Err(unreadable)
                : there.Exists || there.Hidden
                    ? FsError.AlreadyExists<FsMakeDirectoryResult>(MakeDirectoryTool.AlreadyExistsMessage(Virtual(path)))
                    : Judged(new FsMakeDirectoryResult { Status = "created", Path = path });

    // The edits laid over the file as it is — its bytes, never the numbered text read — as the mount's own edit lays
    // them (its TextEditMatching), so an edit is refused exactly where the mount's would be for its text. Read whole
    // up to the call's ceiling, as a command's read of it would be.
    public async Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        if (Unoffered<FsEditResult>(VfsTextEditTool.Name) is { } unoffered)
        {
            return unoffered;
        }

        switch (await WholeFile.ReadAsync(new FileSystemResolution(inner, path, mountPoint), mock.MaxFileBytes, ct))
        {
            case WholeFile.Refused { Error: var error }:
                return new FsResult<FsEditResult>.Err(error);
            case WholeFile.TooLarge:
                return FsError.Invalid<FsEditResult>(
                    $"{Virtual(path)} is larger than {mock.MaxFileBytes} bytes, the most a mocked edit reads to judge it.");
            case WholeFile.Read { Bytes: var bytes } when Text(bytes) is { } text:
                return TextEdits.Judge(mount?.EditMatching ?? TextEditMatching.Unique, text, edits).TryGetValue(out var applied, out var unmatched)
                    ? Judged(new FsEditResult
                    {
                        Status = "success",
                        FilePath = path,
                        TotalOccurrencesReplaced = applied.Sum(e => e.OccurrencesReplaced),
                        Edits = applied
                    })
                    : new FsResult<FsEditResult>.Err(unmatched);
            default:
                return FsError.Invalid<FsEditResult>($"{Virtual(path)} is not a text file, so it cannot be edited as text.");
        }
    }

    // Something is there to remove; a directory goes whole, as the tool's remove takes it.
    public async Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
        Unoffered<FsRemoveResult>(VfsRemoveTool.Name)
        ?? await ThereAsync<FsRemoveResult>(path, ct)
        ?? Judged(new FsRemoveResult
        {
            Status = "success",
            Message = "Nothing was removed: this call's writes are made nowhere.",
            OriginalPath = path,
            TrashPath = ""
        });

    // The mount's own move: its source is there; what the destination holds is the mount's to judge.
    public async Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
        Unoffered<FsMoveResult>(VfsMoveTool.Name)
        ?? await ThereAsync<FsMoveResult>(sourcePath, ct)
        ?? Judged(new FsMoveResult
        {
            Status = "ok",
            Message = "Nothing was moved: this call's writes are made nowhere.",
            Source = sourcePath,
            Destination = destinationPath
        });

    // Judged as a move of the directory looked in: which of it the mount would take is not asked.
    public async Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
        string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct) =>
        Unoffered<FsMoveMatchingResult>(VfsMoveTool.Name)
        ?? await ThereAsync<FsMoveMatchingResult>(sourcePath, ct)
        ?? Judged(new FsMoveMatchingResult { Moved = 0, Failed = 0, Note = "Nothing was moved: this call's writes are made nowhere." });

    // The mount's own copy, judged as its move is.
    public async Task<FsResult<FsCopyResult>> CopyAsync(
        string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
        Unoffered<FsCopyResult>(VfsCopyTool.Name)
        ?? await ThereAsync<FsCopyResult>(sourcePath, ct)
        ?? Judged(new FsCopyResult { Status = "ok", Source = sourcePath, Destination = destinationPath, Bytes = 0 });

    // The byte write a cross-mount transfer streams into: the mount takes bytes (refused as the mount's own byte write
    // refuses, for the transfer to answer as it answers that), nothing there unless it overwrites, and the source's
    // first chunk asked for, so a source that cannot be read fails here as the real stream would — but never the rest
    // of it, which would be the whole file to judge a write made nowhere.
    public async Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (mount is { TakesBytes: false })
        {
            throw new NotSupportedException(FileSystemBackendBase.UnsupportedMessage(mount.Name, FileSystemBackendBase.BlobWriteOperation));
        }

        if (!(await WhatIsAtAsync(path, ct)).TryGetValue(out var there, out var unreadable))
        {
            throw new FileSystemOperationException(unreadable);
        }

        if (!overwrite && (there.Exists || there.Hidden))
        {
            throw new FileSystemOperationException(
                ((FsResult<FsBlobWriteResult>.Err)FsError.AlreadyExists<FsBlobWriteResult>(BlobWriteTool.AlreadyExistsMessage(Virtual(path)))).Error);
        }

        await using (var source = chunks.GetAsyncEnumerator(ct))
        {
            await source.MoveNextAsync();
        }

        mock.Judge();
        return 0;
    }

    // One action file run by itself (BareAction.Parse) or nothing: behind the mock nothing may run for real, and a
    // command line can do anything a shell does. The action is judged as an app's run is — the mount offers exec,
    // an action file is at `<path>/<name>`, or beside it where `path` is an action's own, which every mount runs as from
    // its directory — and answered as the run would end: an action there as one that
    // printed nothing and ended well, one not there (no file, or a file that is no action) as a catalog answers an
    // action it does not have, exit 127 naming it and the directory's action files. Its words are the catalog's
    // alone to judge. The answer's cwd is the directory, which a check's report names the action's path by.
    public async Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
    {
        if (Unoffered<FsExecResult>(VfsExecTool.Name) is { } unoffered)
        {
            return unoffered;
        }

        if (BareAction.Parse(command, quotedLineBreaks: true) is not { } action)
        {
            return new FsResult<FsExecResult>.Err(NoBareAction);
        }

        if (!(await WhatIsAtAsync(path, ct)).TryGetValue(out var named, out var unreadable))
        {
            return new FsResult<FsExecResult>.Err(unreadable);
        }

        var trimmed = path.TrimEnd('/');
        var directory = named is { Exists: true, Executable: true } ? trimmed[..Math.Max(0, trimmed.LastIndexOf('/'))] : trimmed;
        if (!(await WhatIsAtAsync($"{directory}/{action.Name}", ct)).TryGetValue(out var there, out unreadable))
        {
            return new FsResult<FsExecResult>.Err(unreadable);
        }

        return there is { Exists: true, Executable: true }
            ? Judged(Ran(directory, "", 0))
            : Judged(Ran(directory, BareAction.NotFound(action.Name, await ActionsAtAsync(directory, ct)), BareAction.NotFoundExit));
    }

    private static FsExecResult Ran(string path, string stderr, int exitCode) => new()
    {
        Stdout = "", Stderr = stderr, ExitCode = exitCode, Truncated = false, TimedOut = false, DurationMs = 0, Cwd = path
    };

    // The action files a directory lists, by name; none where it cannot be listed.
    private async Task<IReadOnlyList<string>> ActionsAtAsync(string path, CancellationToken ct) =>
        (await inner.GlobAsync(path, "*", ct)).TryGetValue(out var listed, out _)
            ? [.. (listed.Executables ?? []).Select(e => e.TrimEnd('/')[(e.TrimEnd('/').LastIndexOf('/') + 1)..])]
            : [];

    // A command line under the mock that is no one action file run by itself: what it would change cannot be judged.
    public static readonly ToolErrorResult NoBareAction = ToolError.PermissionDenied(
        "This call's writes are made nowhere (a check's), so it runs one action file by itself or nothing: this command "
        + "line is no such run, and what a command line would change cannot be judged without running it.",
        "Run one action file as `./<name> <words>`, nothing chained, piped, redirected or substituted, or answer without running it.");

    // Where the mount publishes operations without the tool's, the refusal its own call would have answered: the
    // mount's, which a mocked call never reaches.
    private FsResult<T>? Unoffered<T>(string toolName) where T : class =>
        mount is not null && !mount.Offers(toolName)
            ? new FsResult<T>.Err(FileSystemBackendBase.UnsupportedError(mount.Name, mount.MountPoint, toolName, mount.Capabilities))
            : null;

    private FsResult<T> Judged<T>(T result) where T : class
    {
        mock.Judge();
        return new FsResult<T>.Ok(result);
    }

    private async Task<FsResult<T>?> ThereAsync<T>(string path, CancellationToken ct) where T : class =>
        (await WhatIsAtAsync(path, ct)).TryGetValue(out var there, out var unreadable)
            ? there.Exists ? null : FsError.NotFound<T>(Virtual(path))
            : new FsResult<T>.Err(unreadable);

    // The mount's info, a path it answers not found for being nothing there, as much as one it answers absent. A
    // mount with no info cannot be judged, and says so in its own envelope (a proxied mount without fs_info answers
    // the call unknown), so the mocked write is refused there where the real one might not be.
    private async Task<FsResult<FsInfoResult>> WhatIsAtAsync(string path, CancellationToken ct)
    {
        var info = await inner.InfoAsync(path, ct);
        return info is FsResult<FsInfoResult>.Err { Error.ErrorCode: ToolError.Codes.NotFound }
            ? new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = false, Path = path })
            : info;
    }

    private string Virtual(string path) => FileSystemResolution.ToVirtualPath(mountPoint, path);

    private static string? Text(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}