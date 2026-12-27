using Domain.DTOs.FileSystem;
using Microsoft.Win32.SafeHandles;

namespace Domain.Tools.Files;

// A file's place on disk, which no link leads to: a link sent to stays the link it is, and what it leads to is the place,
// there yet or not. `room` refuses the root as many more bytes than it holds now, where its owner bounds it.
public sealed class DiskPlace(DiskEnd at, Func<long, Task<ToolErrorResult?>>? room = null) : IArrivalPlace
{
    // Whatever another program has a file open for, it is no reason not to write what the file holds.
    private const FileShare Shared = FileShare.ReadWrite | FileShare.Delete;

    // The places something is being put in now, by a name two spellings of one share where the disk ignores case.
    private static readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

    public string Key => at.Path;

    public async Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (Refusal(part) is { } refused)
        {
            return refused;
        }

        // Before the rest of a long file is sent for nothing.
        if (part.Offset == 0)
        {
            TryWriting(at.Path, isWhole: part.Last);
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
    // is tried there, since an app's repository keeps none that is empty.
    private static void TryWriting(string place, bool isWhole)
    {
        if (File.Exists(place))
        {
            Written(place).Dispose();
        }
        else if (!isWhole)
        {
            var tried = Beside(DiskTransfer.NearestThere(Path.GetDirectoryName(place))!);
            Directory.CreateDirectory(tried);
            Directory.Delete(tried);
        }
    }

    // Unbuffered, so that a write the disk refused is not tried again with whatever is written next.
    private static FileStream Written(string path) => new(path, FileMode.Open, FileAccess.Write, Shared, bufferSize: 0);

    private static string Beside(string directory) => Path.Combine(directory, $"{ArrivingFiles.Name}-{Guid.NewGuid():N}");

    public Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(at.Path)!);
        return Task.FromResult(Alone(at.Path, () => Put(part, file)));
    }

    // One file at a time in one place: two would mix what they write over it, and of two that may not replace anything the
    // second has to find the first.
    private static T Alone<T>(string place, Func<T> act)
    {
        lock (_taken)
        {
            while (!_taken.Add(place))
            {
                System.Threading.Monitor.Wait(_taken);
            }
        }

        try
        {
            return act();
        }
        finally
        {
            lock (_taken)
            {
                _taken.Remove(place);
                System.Threading.Monitor.PulseAll(_taken);
            }
        }
    }

    private ToolErrorResult? Put(BlobPart part, string file)
    {
        if (!File.Exists(at.Path))
        {
            PutNew(file);
            return null;
        }

        if (!part.Overwrite)
        {
            return AlreadyThere;
        }

        WriteOver(file);
        return null;
    }

    // Made in its own directory, which gives it the group and the access any file made there gets, and named once whole.
    private void PutNew(string file)
    {
        var beside = Beside(Path.GetDirectoryName(at.Path)!);
        try
        {
            using (var made = new FileStream(beside, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Pour(file, made);
            }

            DiskTransfer.Rename(beside, at.Path);
        }
        finally
        {
            File.Delete(beside);
        }
    }

    // Never replaced by another file: whose it is, its group, its access list and its label stay its own, none of which
    // can be asked from here to be given to another, and a program that has it open keeps it.
    private void WriteOver(string file)
    {
        using var there = Written(at.Path);
        if (there.SafeFileHandle.Type != FileHandleType.RegularFile)
        {
            Pour(file, there);
            return;
        }

        var before = $"{file}.before";
        try
        {
            using (var kept = new FileStream(before, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Pour(at.Path, kept);
            }

            try
            {
                Fill(there, file);
            }
            catch
            {
                Fill(there, before);
                throw;
            }
        }
        finally
        {
            File.Delete(before);
        }
    }

    // Cut to its length only at the end: a disk that fills on the way still has the room of what was there, to put back.
    private static void Fill(FileStream there, string with)
    {
        there.Position = 0;
        Pour(with, there);
        there.SetLength(there.Position);
    }

    private static void Pour(string from, Stream into)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, Shared);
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