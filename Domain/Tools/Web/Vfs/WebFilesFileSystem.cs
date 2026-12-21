using System.Runtime.CompilerServices;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.Config;
using Domain.Tools.Files;

namespace Domain.Tools.Web.Vfs;

// The browser's file area as a mount: what a page handed over is read or copied out of here, and what
// a page is to be given is copied in first. Each call sees its own conversation's directory as the
// whole mount, so no path of one reaches another's.
public sealed class WebFilesFileSystem(WebFileAreas areas, IFileSystemClient client) : FileSystemBackendBase
{
    public const string Name = "web";

    public const string MountDescription =
        "The browser's files for this conversation: a file a page hands over (a download) lands here, and "
        + "a file a page is to be given (web_action `upload`) is copied here first. Kept a day and bounded "
        + "in size: copy what should last to another mount.";

    public static readonly ToolErrorResult NoConversation = ToolError.Result(
        ToolError.Codes.InvalidArgument,
        "This call names no conversation, and the browser keeps each conversation's files apart, so there is "
        + "nowhere for it to act.");

    // The registrar reads what each operation says from the mount itself, which is nobody's view: the
    // words are the disk root's, asked of one that serves no call.
    private readonly TextDiskFileSystem _prose = new(
        Name, MountDescription, client, new LibraryPathConfig(areas.Root), allowedExtensions: null);

    private TextDiskFileSystem? _disk;
    private WebFileArea? _area;

    private TextDiskFileSystem Disk => _disk ?? throw new FileSystemOperationException(NoConversation);

    private WebFileArea Area => _area ?? throw new FileSystemOperationException(NoConversation);

    public override FileSystemBackendBase For(FileSystemCaller caller)
    {
        if (caller.Conversation is not { AgentId.Length: > 0, ConversationId.Length: > 0 } conversation)
        {
            throw new FileSystemOperationException(NoConversation);
        }

        var view = (WebFilesFileSystem)MemberwiseClone();
        view._area = areas.For(ConversationScope.Build(conversation.AgentId, conversation.ConversationId));
        view._disk = new TextDiskFileSystem(
            Name, MountDescription, client, new LibraryPathConfig(view._area.Directory), allowedExtensions: null);
        return view;
    }

    public override string FilesystemName => Name;

    public override string DescribeMount => MountDescription;

    public override string DescribeRead => _prose.DescribeRead;

    public override string DescribeInfo => _prose.DescribeInfo;

    public override string DescribeGlob => _prose.DescribeGlob;

    public override string DescribeMove => _prose.DescribeMove;

    public override string DescribeCopy => _prose.DescribeCopy;

    public override string DescribeBlobRead => _prose.DescribeBlobRead;

    public override string DescribeBlobWrite => _prose.DescribeBlobWrite;

    public override string DescribeDelete =>
        "Deletes a file or directory from the browser's files. Nothing here is kept in a trash.";

    public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        Disk.ReadAsync(path, offset, limit, ct);

    public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) => Disk.InfoAsync(path, ct);

    public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        Disk.GlobAsync(basePath, pattern, ct);

    public override Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, CancellationToken ct) =>
        Disk.MoveAsync(sourcePath, destinationPath, ct);

    // A staging place keeps no trash: what is deleted would only wait there for the sweep.
    public override Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct)
    {
        var jail = new PathJail(Area.Directory);
        if (!jail.TryResolve(path.TrimStart('/'), out var resolved) || resolved == jail.Root)
        {
            return Task.FromResult(Invalid<FsRemoveResult>(jail.DeniedMessage));
        }

        if (File.Exists(resolved))
        {
            File.Delete(resolved);
        }
        else if (Directory.Exists(resolved))
        {
            Directory.Delete(resolved, recursive: true);
        }
        else
        {
            return Task.FromResult(NotFound<FsRemoveResult>(path));
        }

        return Task.FromResult<FsResult<FsRemoveResult>>(new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
        {
            Status = "success",
            Message = "Deleted",
            OriginalPath = path,
            TrashPath = ""
        }));
    }

    public override async Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        Area.Resolve(sourcePath) is { } source && new FileInfo(source).Length > Area.Room
            ? Full<FsCopyResult>()
            : await Disk.CopyAsync(sourcePath, destinationPath, overwrite, createDirectories, ct);

    public override Task<FsResult<FsBlobReadResult>> ReadBlobAsync(string path, long offset, int length, CancellationToken ct) =>
        Disk.ReadBlobAsync(path, offset, length, ct);

    // base64 spells three bytes in four characters; the padding makes this an over-count by at most two.
    public override async Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
        string path, string contentBase64, long offset, bool overwrite, bool createDirectories, CancellationToken ct) =>
        contentBase64.Length / 4 * 3 > Area.Room
            ? Full<FsBlobWriteResult>()
            : await Disk.WriteBlobAsync(path, contentBase64, offset, overwrite, createDirectories, ct);

    public override IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct) =>
        Disk.ReadChunksAsync(path, ct);

    public override Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        Disk.WriteChunksAsync(path, Bounded(chunks, Area.Room, ct), overwrite, createDirectories, ct);

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> Bounded(
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks, long room, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var chunk in chunks.WithCancellation(ct))
        {
            room -= chunk.Length;
            if (room < 0)
            {
                throw new FileSystemOperationException(FullError);
            }

            yield return chunk;
        }
    }

    private ToolErrorResult FullError => ToolError.Result(
        ToolError.Codes.QuotaExceeded,
        $"The browser's files for this conversation are bounded at {areas.MaxAreaBytes / (1024 * 1024)} MB, and this "
        + "would not fit.",
        "Delete what is no longer needed from /web, or copy it to another mount first.");

    private FsResult<T> Full<T>() where T : class => new FsResult<T>.Err(FullError);
}