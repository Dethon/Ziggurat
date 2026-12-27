using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

// A file's place on disk, which no link leads to: a link sent to stays the link it is, and what it leads to is the place,
// there yet or not. `room` refuses the root as many more bytes than it holds now, where its owner bounds it.
public sealed class DiskPlace(DiskEnd at, Func<long, Task<ToolErrorResult?>>? room = null) : IArrivalPlace
{
    public string Key => at.Path;

    public async Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (Refusal(part) is { } refused)
        {
            return refused;
        }

        // Before the rest of a long file is sent for nothing.
        if (part.Offset == 0 && !part.Last)
        {
            TryWriting(at.Path);
        }

        return room is null ? null : await room(part.End - LengthOf(at.Path));
    }

    private ToolErrorResult? Refusal(BlobPart part) =>
        Directory.Exists(at.Path) ? DiskTransfer.OfAnotherKind(at.Name, isDirectory: true)
        : File.Exists(at.Path) && !part.Overwrite ? AlreadyThere
        : DiskTransfer.NoWayTo(at, part.CreateDirectories);

    private ToolErrorResult AlreadyThere =>
        ToolError.Result(ToolError.Codes.AlreadyExists, BlobWriteTool.AlreadyExistsMessage(at.Name));

    // Fails as a write would: on the file there, or on the nearest directory there is where none is. A directory is what
    // is tried there, since an app's repository keeps none that is empty. A file that holds nothing is left untried: it may
    // be a pipe, whose reader takes the trial's end for that of the file.
    private static void TryWriting(string place)
    {
        if (File.Exists(place))
        {
            if (LengthOf(place) > 0)
            {
                WholeFile.Written(place).Dispose();
            }
        }
        else
        {
            var tried = ArrivingFiles.Beside(DiskTransfer.NearestThere(Path.GetDirectoryName(place))!);
            Directory.CreateDirectory(tried);
            Directory.Delete(tried);
        }
    }

    public Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(at.Path)!);
        return Task.FromResult(WholeFile.Put(file, at.Path, part.Overwrite) ? null : AlreadyThere);
    }

    // The file grows under its own name, and only its sender knows that it is not whole yet.
    public async Task<FsResult<FsBlobWriteResult>> WriteAsync(BlobPart part, byte[] bytes, CancellationToken ct)
    {
        if (room is not null && await room(part.End - LengthOf(at.Path)) is { } full)
        {
            return new FsResult<FsBlobWriteResult>.Err(full);
        }

        if (Directory.Exists(at.Path))
        {
            return new FsResult<FsBlobWriteResult>.Err(DiskTransfer.OfAnotherKind(at.Name, isDirectory: true));
        }

        if (part.CreateDirectories)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(at.Path)!);
        }

        if (part.Offset == 0)
        {
            if (File.Exists(at.Path) && !part.Overwrite)
            {
                return new FsResult<FsBlobWriteResult>.Err(AlreadyThere);
            }

            await File.WriteAllBytesAsync(at.Path, bytes, ct);
        }
        else
        {
            // A nonzero offset is only legal as the continuation of a write this caller started at
            // offset 0, and a continuation lands exactly at the current end. Without overwrite, a
            // cold call whose offset is anywhere else must not open the file it did not create.
            var currentLength = File.Exists(at.Path) ? new FileInfo(at.Path).Length : (long?)null;
            if (!part.Overwrite && currentLength != part.Offset)
            {
                return FsError.Invalid<FsBlobWriteResult>(
                    $"offset {part.Offset} does not continue {at.Name} (current length: {currentLength?.ToString() ?? "no file"}); "
                    + "without overwrite, a nonzero-offset chunk must append exactly at the end of the file.");
            }

            await using var stream = new FileStream(at.Path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            stream.Seek(part.Offset, SeekOrigin.Begin);
            await stream.WriteAsync(bytes, ct);
        }

        return new FsResult<FsBlobWriteResult>.Ok(new FsBlobWriteResult
        {
            Path = part.Path,
            BytesWritten = bytes.Length,
            TotalBytes = LengthOf(at.Path)
        });
    }

    private static long LengthOf(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : 0;
}