using System.Security.Cryptography;
using System.Text;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

// The files on their way to one mount from another, a part a call. Until the part that says it is the last one a file is
// kept aside, under a name no mount has a path to, and what is at its place stays as it was; then it is put there
// whole (WholeFile). A transfer that breaks off or is refused leaves the place alone, and what it brought goes: at once
// where it was refused, and an hour after its last part where nobody finished it.
//
// `beside`: a directory of the mount's own, which has the room for what is to end there and outlives the server. Null
// keeps them with what else is temporary, for a mount watched by something that would take them for its own.
public sealed class ArrivingFiles
{
    // The start of every name an arriving file has beside a mount's own.
    public const string Name = ".ziggurat-arriving";

    private const UnixFileMode ServerAlone = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly TimeSpan _keep = TimeSpan.FromHours(1);

    // What could not be undone yet, which may be all there is of the file that was there: its disk may be away.
    private static readonly TimeSpan _keepHalves = TimeSpan.FromDays(7);

    private readonly TimeProvider _clock;
    private readonly ITimer _sweep;
    private readonly Lock _sweeping = new();
    private bool _armed;

    // Where files are kept, the one to keep the next in first.
    private IReadOnlyList<string> _kept;

    public ArrivingFiles(string? beside, TimeProvider clock)
    {
        _kept = [beside is null ? Aside : Path.Combine(beside, Name)];
        _clock = clock;
        _sweep = clock.CreateTimer(_ => Sweep(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        // What a server that stopped had kept, at once, but with no one waiting for it.
        lock (_sweeping)
        {
            Arm(TimeSpan.Zero);
        }
    }

    // Each user's own: what one makes there another could not write to.
    private static string Aside => Path.Combine(Path.GetTempPath(), $"{Name}-{Environment.UserName}");

    // A name of its own for one on its way from there into its place, in the directory that place is in.
    public static string Beside(string directory) => Path.Combine(directory, $"{Name}-{Guid.NewGuid():N}");

    // Whether an entry of a directory is what files are kept in, or one on its way from there into its place. In any case:
    // some disks find it by each.
    public static bool IsOne(ReadOnlySpan<char> name) => name.StartsWith(Name, StringComparison.OrdinalIgnoreCase);

    // Whether a path under a root goes through one.
    public static bool Holds(string relative) =>
        IsOne(relative) || relative.Contains($"{Path.DirectorySeparatorChar}{Name}", StringComparison.OrdinalIgnoreCase);

    public async Task<FsResult<FsBlobWriteResult>> TakeAsync(BlobPart part, IArrivalPlace place, CancellationToken ct)
    {
        if (part.Offset < 0)
        {
            return FsError.Invalid<FsBlobWriteResult>("offset must not be negative.");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(part.ContentBase64);
        }
        catch (FormatException ex)
        {
            return FsError.Invalid<FsBlobWriteResult>($"contentBase64 is not valid base64: {ex.Message}");
        }

        return part.Transfer is { } transfer
            ? await KeepAsync(part, bytes, NameOf(transfer, place), place, ct)
            : await WriteAsync(part, bytes, place, ct);
    }

    // What the sender had there before may be cut short by now, so nothing is said of it.
    private static async Task<FsResult<FsBlobWriteResult>> WriteAsync(BlobPart part, byte[] bytes, IArrivalPlace place, CancellationToken ct)
    {
        try
        {
            return await place.WriteAsync(part, bytes, ct);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not FileSystemOperationException)
        {
            return FsError.Fail<FsBlobWriteResult>(ToolError.CodeFor(ex), $"'{part.Path}' was not written.", $"{DiskFailure.Said(ex)}.");
        }
    }

    private async Task<FsResult<FsBlobWriteResult>> KeepAsync(
        BlobPart part, byte[] bytes, string name, IArrivalPlace place, CancellationToken ct)
    {
        var stays = false;
        try
        {
            var refused = await place.RefusalAsync(part, bytes, ct)
                          ?? await AppendAsync(part, bytes, name, ct)
                          ?? (part.Last ? await place.PlaceAsync(part, Kept(name)!, ct) : null);
            stays = refused is null && !part.Last;
            return refused is not null
                ? new FsResult<FsBlobWriteResult>.Err(refused)
                : new FsResult<FsBlobWriteResult>.Ok(new FsBlobWriteResult
                {
                    Path = part.Path,
                    BytesWritten = bytes.Length,
                    TotalBytes = part.Offset + bytes.Length
                });
        }
        catch (HalfWrittenException ex)
        {
            return FsError.Fail<FsBlobWriteResult>(
                ToolError.Codes.PartialSuccess, $"'{part.Path}' may be left half written.",
                $"{DiskFailure.Said(ex)}. What was there before could not be put back: the server keeps it, and tries again every hour for a week.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not FileSystemOperationException)
        {
            return FsError.Fail<FsBlobWriteResult>(
                ToolError.CodeFor(ex), $"'{part.Path}' was not written.", $"{DiskFailure.Said(ex)}. What was there before is as it was.");
        }
        finally
        {
            if (!stays && Kept(name) is { } left)
            {
                Delete(left);
            }
        }
    }

    private async Task<ToolErrorResult?> AppendAsync(BlobPart part, byte[] bytes, string name, CancellationToken ct)
    {
        var kept = Kept(name);
        var length = kept is null ? 0 : new FileInfo(kept).Length;
        if (length != part.Offset)
        {
            return ToolError.Result(
                ToolError.Codes.InvalidArgument,
                $"offset {part.Offset} does not continue this transfer to {part.Path}, of which {length} bytes were kept.",
                "Send the file again from its start: no part of it is kept any more.");
        }

        await using (var file = kept is null ? Begun(name) : new FileStream(kept, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            kept = file.Name;
            await file.WriteAsync(bytes, ct);
        }

        File.SetLastWriteTimeUtc(kept, _clock.GetUtcNow().UtcDateTime);
        lock (_sweeping)
        {
            Arm(_keep);
        }

        return null;
    }

    // By what only its own parts share, so that no two transfers are ever one file, after what all to its place do.
    private static string NameOf(string transfer, IArrivalPlace place) => $"{Digest(place.Key)}-{Digest(transfer)}";

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Two transfers to one place may both be on their way. Of more, what was heard of longest ago is a copy that failed and
    // was tried again, and an hour of those would fill the disk.
    private void MakeWay(string name) =>
        _kept.SelectMany(FilesIn)
            .Where(file => Path.GetFileName(file.AsSpan()).StartsWith(name.AsSpan(0, name.IndexOf('-')), StringComparison.Ordinal))
            .Where(file => !Path.HasExtension(file) && !WholeFile.IsHalfway(file))
            .OrderByDescending(File.GetLastWriteTimeUtc).Skip(1).ToList()
            .ForEach(Delete);

    private string? Kept(string name) => _kept.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);

    // A disk that takes no directory of the server's at its root may still take the file deeper in, so such a file is kept
    // with what else is temporary.
    private FileStream Begun(string name)
    {
        MakeWay(name);
        try
        {
            return BegunIn(_kept[0], name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && _kept[0] != Aside)
        {
            _kept = [_kept[0], Aside];
            return BegunIn(Aside, name);
        }
    }

    // Open to the server alone.
    private static FileStream BegunIn(string directory, string name)
    {
        _ = OperatingSystem.IsWindows() ? Directory.CreateDirectory(directory) : Directory.CreateDirectory(directory, ServerAlone);
        Claim(directory);
        return new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    // Anybody of the machine can make the temporary one first, and what is kept there says what the server writes next, and
    // where. Only a directory's owner may set its mode.
    private static void Claim(string directory)
    {
        if (!OperatingSystem.IsWindows() && directory == Aside)
        {
            File.SetUnixFileMode(directory, ServerAlone);
        }
    }

    // One that cannot be deleted now is met again by the next sweep.
    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Sweep()
    {
        // Aside too, where a server that is gone may have had to keep them. Not under the lock, which every part takes: a
        // film may have to be put back.
        WholeFile.UndoHalves(_kept.Append(Aside).Distinct().SelectMany(FilesIn));
        lock (_sweeping)
        {
            _armed = false;
            var kept = _kept.SelectMany(FilesIn)
                .Select(file => (File: file, Left: File.GetLastWriteTimeUtc(file)
                    + (WholeFile.IsHalfway(file) ? _keepHalves : _keep) - _clock.GetUtcNow().UtcDateTime))
                .ToLookup(file => file.Left > TimeSpan.Zero);
            kept[false].ToList().ForEach(file => Delete(file.File));
            if (kept[true].Any())
            {
                Arm(kept[true].Select(file => file.Left).Append(_keep).Min());
            }
        }
    }

    // Nothing answers for a sweep that fails: it runs on a timer, and as a server starts.
    private static string[] FilesIn(string directory)
    {
        try
        {
            Claim(directory);
            return Directory.GetFiles(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Arm(TimeSpan due)
    {
        if (!_armed)
        {
            // Before it can run, which may be at once.
            _armed = true;
            _sweep.Change(due, Timeout.InfiniteTimeSpan);
        }
    }
}