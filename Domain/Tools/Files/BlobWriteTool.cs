using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

public class BlobWriteTool(string rootPath, ArrivingFiles arriving)
{
    private readonly PathJail _jail = new(rootPath);

    // A byte write onto a file there without overwrite, named once for every judge of one (a mocked transfer too).
    public static string AlreadyExistsMessage(string path) => $"File already exists: {path}";

    // `onDisk`: where the file goes, for a caller whose own name for it is not a path under this root. `room`: refuses the
    // root as many more bytes than it holds now, where its owner bounds it.
    public Task<FsResult<FsBlobWriteResult>> RunAsync(
        BlobPart part, CancellationToken ct, string? onDisk = null, Func<long, Task<ToolErrorResult?>>? room = null) =>
        _jail.TryResolve(onDisk ?? part.Path, out var resolved)
            ? arriving.TakeAsync(part, new DiskPlace(new DiskEnd(resolved, part.Path), room), ct)
            : Task.FromResult(FsError.Invalid<FsBlobWriteResult>(_jail.DeniedMessage));
}