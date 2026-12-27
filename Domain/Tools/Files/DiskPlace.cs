using Domain.DTOs.FileSystem;
using Microsoft.Win32.SafeHandles;

namespace Domain.Tools.Files;

// A file's place on disk. `room` refuses the root as many more bytes than it holds now, where its owner bounds it.
public sealed class DiskPlace(DiskEnd at, Func<long, Task<ToolErrorResult?>>? room = null) : IArrivalPlace
{
    // Linux's number for EBUSY: what a rename onto a mount of its own answers.
    private const int Busy = 16;

    // Held to look at a place and take it, so that of two files that may not replace anything the second finds the first.
    private static readonly Lock _taking = new();

    public string Key => at.Path;

    // A link stays the link it is, and what it leads to is what is written, there yet or not.
    private string Place => new FileInfo(at.Path) is { LinkTarget: not null } link
        ? link.ResolveLinkTarget(returnFinalTarget: true)!.FullName
        : at.Path;

    public async Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (Refusal(part) is { } refused)
        {
            return refused;
        }

        var place = Place;
        // Before the rest of a long file is sent for nothing.
        if (part.Offset == 0)
        {
            TryWriting(place, isWhole: part.Last);
        }

        return room is null ? null : await room(part.End - LengthOf(place));
    }

    private ToolErrorResult? Refusal(BlobPart part) =>
        Directory.Exists(at.Path) ? DiskTransfer.OfAnotherKind(at.Name, isDirectory: true)
        : File.Exists(at.Path) && !part.Overwrite ? AlreadyThere
        : DiskTransfer.NoWayTo(at, part.CreateDirectories);

    private ToolErrorResult AlreadyThere =>
        ToolError.Result(ToolError.Codes.AlreadyExists, BlobWriteTool.AlreadyExistsMessage(at.Name));

    // Fails as a write would: on the file there, or on the nearest directory there is where none is. A directory is what
    // is tried there, since an app's repository keeps none that is empty.
    private static void TryWriting(string place, bool isWhole)
    {
        if (File.Exists(place))
        {
            Opened(place).Dispose();
        }
        else if (!isWhole)
        {
            var tried = Beside(DiskTransfer.NearestThere(Path.GetDirectoryName(place))!);
            Directory.CreateDirectory(tried);
            Directory.Delete(tried);
        }
    }

    private static SafeFileHandle Opened(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    private static string Beside(string directory) => Path.Combine(directory, $"{ArrivingFiles.Name}-{Guid.NewGuid():N}");

    public Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct)
    {
        var place = Place;
        Directory.CreateDirectory(Path.GetDirectoryName(place)!);
        if (File.Exists(place) && !IsOrdinary(place))
        {
            using var device = Written(place);
            Pour(file, device);
            return Task.FromResult<ToolErrorResult?>(null);
        }

        if (part.Overwrite && File.Exists(place) && !IsOurs(place))
        {
            WriteOver(file, place);
            return Task.FromResult<ToolErrorResult?>(null);
        }

        try
        {
            return Task.FromResult(Placed(file, place, part.Overwrite));
        }
        // Its directory takes no new entry, or it is a mount of its own: only what the file there holds can change.
        catch (Exception ex) when (part.Overwrite && File.Exists(place) && ex is UnauthorizedAccessException or IOException { HResult: Busy })
        {
            WriteOver(file, place);
            return Task.FromResult<ToolErrorResult?>(null);
        }
    }

    // A file that is somebody else's, which its group lets the server write, stays theirs: put in its place, one of the
    // server's own would shut out whoever works with it. Only a file's owner may set its mode, or root, who is not told
    // whose it is.
    private static bool IsOurs(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path));
            return !Environment.IsPrivilegedProcess;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A device is written to and never replaced by a file.
    private static bool IsOrdinary(string path)
    {
        using var open = Opened(path);
        return open.Type == FileHandleType.RegularFile;
    }

    private ToolErrorResult? Placed(string file, string place, bool overwrite)
    {
        try
        {
            return Taken(file, place, overwrite);
        }
        catch (IOException ex) when (DiskTransfer.IsAnotherDisk(ex, file, place))
        {
            var beside = Beside(Path.GetDirectoryName(place)!);
            try
            {
                File.Copy(file, beside);
                return Taken(beside, place, overwrite);
            }
            finally
            {
                File.Delete(beside);
            }
        }
    }

    private ToolErrorResult? Taken(string file, string place, bool overwrite)
    {
        lock (_taking)
        {
            if (!File.Exists(place))
            {
                DiskTransfer.Rename(file, place);
                return null;
            }

            if (!overwrite)
            {
                return AlreadyThere;
            }

            KeepMode(place, file);
            // Fails between two disks, where a move would go on to copy in place.
            File.Replace(file, place, destinationBackupFileName: null);
            return null;
        }
    }

    // Who may read, change or run the file stays as it was; a disk that knows no modes has none to keep.
    private static void KeepMode(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(to, File.GetUnixFileMode(from) & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void WriteOver(string file, string place)
    {
        var before = $"{file}.before";
        File.Copy(place, before);
        try
        {
            Fill(place, file);
        }
        catch
        {
            Fill(place, before);
            throw;
        }
        finally
        {
            File.Delete(before);
        }
    }

    // Cut to its length only at the end: a disk that fills on the way still has the room of what was there, to put back.
    private static void Fill(string place, string with)
    {
        using var there = Written(place);
        Pour(with, there);
        there.SetLength(there.Position);
    }

    private static FileStream Written(string path) =>
        new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    private static void Pour(string from, Stream into)
    {
        using var source = File.OpenRead(from);
        source.CopyTo(into);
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