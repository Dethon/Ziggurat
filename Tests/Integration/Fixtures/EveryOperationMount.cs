using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Domain.Tools.FileSystem;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Tests.Integration.McpServers;

namespace Tests.Integration.Fixtures;

// A mount with every operation there is, a shell of the sandbox's kind among them, that does none of them
// and keeps the name of each that reached it: whatever route a call took here, it is in Reached.
public sealed class EveryOperationMount(EveryOperationMount.Calls calls) : FileSystemBackendBase
{
    public const string Name = "shelf";

    public sealed class Calls
    {
        private readonly ConcurrentQueue<string> _reached = new();

        // By the wire's names (FileSystemOperations).
        public IReadOnlyList<string> Reached => [.. _reached];

        public void Clear() => _reached.Clear();

        internal void Add(string operation) => _reached.Enqueue(operation);
    }

    public static Task<RunningServer> StartAsync(Calls calls) => InMemoryMcpServer.StartAsync(services => services
        .AddSingleton(calls)
        .AddSingleton<EveryOperationMount>()
        .AddToolServer(new Settings(), ToolResponse.Create)
        .AddFileSystemTools<EveryOperationMount>()
        .AddFileSystemResource<EveryOperationMount>());

    public override string FilesystemName => Name;

    public override string DescribeMount => "Everything a mount can do.";

    public override ShellReach? ShellReach => global::Domain.DTOs.ShellReach.Contained;

    public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        Reached("fs_read", new FsReadResult { FilePath = path, Content = "what it says", TotalLines = 1, Truncated = false });

    public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
        Reached("fs_info", new FsInfoResult { Exists = true, Path = path, IsDirectory = path.Trim('/').Length == 0, Size = 4 });

    public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        Reached("fs_glob", new FsGlobResult { Entries = [], Truncated = false, Total = 0 });

    public override Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct) =>
        Reached("fs_create", new FsCreateResult { Status = "created", FilePath = path, Size = "1 B", Lines = 1 });

    public override Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct) =>
        Reached("fs_edit", new FsEditResult { Status = "edited", FilePath = path, TotalOccurrencesReplaced = 1, Edits = [] });

    public override Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, CancellationToken ct) =>
        Reached("fs_move", new FsMoveResult { Status = "moved", Message = "", Source = sourcePath, Destination = destinationPath });

    public override Task<FsResult<FsCopyResult>> CopyAsync(
        string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
        Reached("fs_copy", new FsCopyResult { Status = "copied", Source = sourcePath, Destination = destinationPath, Bytes = 1 });

    public override Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
        Reached("fs_delete", new FsRemoveResult { Status = "removed", Message = "", OriginalPath = path, TrashPath = "" });

    public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
        Reached("fs_exec", new FsExecResult
        {
            Stdout = "ran", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = ""
        });

    public override Task<FsResult<FsBlobReadResult>> ReadBlobAsync(string path, long offset, int length, CancellationToken ct) =>
        Reached("fs_blob_read", new FsBlobReadResult { ContentBase64 = "YQ==", Eof = true, TotalBytes = 1 });

    public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
        string path, string contentBase64, long offset, bool overwrite, bool createDirectories, CancellationToken ct) =>
        Reached("fs_blob_write", new FsBlobWriteResult { Path = path, BytesWritten = 1, TotalBytes = 1 });

    private Task<FsResult<T>> Reached<T>(string operation, T answer) where T : class
    {
        calls.Add(operation);
        return Task.FromResult<FsResult<T>>(new FsResult<T>.Ok(answer));
    }

    private sealed record Settings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }
}