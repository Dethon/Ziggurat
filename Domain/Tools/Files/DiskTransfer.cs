using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

// One end of a transfer: where it is on disk, and what its caller calls it, which is what an answer says.
public readonly record struct DiskEnd(string Path, string Name)
{
    // The disk's own words of a failure, without the place on disk it keeps the caller's names under: nobody asked by
    // that. Null where the two cannot be told apart.
    public string? Retold(Exception failure)
    {
        var name = Name.TrimStart('/').Replace('/', System.IO.Path.DirectorySeparatorChar);
        return name.Length == 0 || !Path.EndsWith(name, StringComparison.Ordinal) ? null
            : Path.Length == name.Length ? failure.Message
            : failure.Message.Replace(Path[..^name.Length], "", StringComparison.Ordinal);
    }
}

// A file or a whole directory copied or moved from one place on disk to another. Everything that refuses it is asked
// before a byte or a directory is made, so a refused transfer leaves both ends as they were; and what lands is the whole
// of the source, or the answer says it is not. Onto a directory already there it merges, file over file.
//
// A link inside the source is carried as the link it is and never followed: it can lead anywhere, out of the root its
// caller is kept in or back to its own parent.
public static class DiskTransfer
{
    // Linux's numbers: EPERM, EACCES and EXDEV.
    private const int NotPermitted = 1;
    private const int AccessDenied = 13;
    private const int AcrossDevices = 18;

    public static FsResult<FsCopyResult> Copy(DiskEnd source, DiskEnd destination, bool overwrite, bool createDirectories) =>
        Refusal(source, Directory.Exists(source.Path), destination, overwrite, createDirectories) is { } refused
            ? new FsResult<FsCopyResult>.Err(refused)
            : Attempt(source, destination, "copied", landed => new FsCopyResult
            {
                Status = "copied",
                Bytes = CopyWhole(source.Path, destination.Path, landed, CopyContent),
                Source = source.Name,
                Destination = destination.Name
            });

    public static FsResult<FsMoveResult> Move(DiskEnd source, DiskEnd destination, bool overwrite, bool createDirectories) =>
        Refusal(source, IsDirectory(source.Path), destination, overwrite, createDirectories) is { } refused
            ? new FsResult<FsMoveResult>.Err(refused)
            : Attempt(source, destination, "moved", landed =>
            {
                MoveInto(source.Path, destination.Path, landed);
                return new FsMoveResult { Status = "success", Message = "moved", Source = source.Name, Destination = destination.Name };
            });

    // To a place where nothing is: renamed within a disk, and from one to another copied whole and then deleted. A
    // container's own files are another disk to a rename too, where they came with its image.
    public static void Relocate(string source, string destination) => Relocate(source, destination, new Landed());

    private static void Relocate(string source, string destination, Landed landed)
    {
        try
        {
            landed.By(destination, () => Rename(source, destination));
        }
        catch (IOException ex) when (IsAnotherDisk(ex, source, destination))
        {
            CopyWhole(source, destination, landed, CopyEntry);
            Delete(source);
        }
    }

    // Within a disk, to a place where nothing is.
    public static void Rename(string source, string destination)
    {
        try
        {
            // A file or a link as well as a directory, which File.Move is not: between disks it follows the link.
            Directory.Move(source, destination);
        }
        // A rename alone answers a permission it lacks as any other failure of the disk, which reads as one to try again.
        catch (IOException ex) when (!OperatingSystem.IsWindows() && ex.HResult is NotPermitted or AccessDenied)
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
    }

    // How much more its disk holds once a copy is made: what the copy brings, less what it takes the place of.
    public static long Growth(string source, string destination) =>
        Directory.Exists(source)
            ? Entries(source).Sum(entry => IsLink(entry)
                ? -LengthOf(Path.Combine(destination, Path.GetFileName(entry)))
                : Growth(entry, Path.Combine(destination, Path.GetFileName(entry))))
            : LengthOf(IsLink(source) ? new FileInfo(source).ResolveLinkTarget(returnFinalTarget: true)!.FullName : source)
              - LengthOf(destination);

    private static long LengthOf(string path) => new FileInfo(path) is { Exists: true, LinkTarget: null } file ? file.Length : 0;

    public static ToolErrorResult AlreadyThere(string name) => ToolError.Result(
        ToolError.Codes.AlreadyExists,
        $"Destination already exists: {name}",
        "With overwrite a file replaces the one there, and a directory is merged into the one there, its files over theirs.");

    // True of overwrite too: neither takes the other's place.
    public static ToolErrorResult OfAnotherKind(string name, bool isDirectory) => ToolError.Result(
        ToolError.Codes.AlreadyExists,
        isDirectory
            ? $"'{name}' is a directory, and a file cannot take its place."
            : $"'{name}' is a file, and a directory cannot take its place.",
        "Use another name, or remove what is there first.");

    private static ToolErrorResult? Refusal(
        DiskEnd source, bool isDirectory, DiskEnd destination, bool overwrite, bool createDirectories)
    {
        if (!Exists(source.Path))
        {
            return ToolError.Result(ToolError.Codes.NotFound, $"Path not found: {source.Name}");
        }

        if (source.Path == destination.Path || LandsWithin(source.Path, isDirectory, destination.Path))
        {
            return Invalid($"'{destination.Name}' is '{source.Name}' itself, or inside it.");
        }

        if (NoWayTo(destination, createDirectories) is { } noWay)
        {
            return noWay;
        }

        if (!IsTaken(source.Path, destination.Path))
        {
            return null;
        }

        return overwrite
            ? Clash(source.Path, isDirectory, destination, Directory.Exists(destination.Path), source, destination)
            : AlreadyThere(destination.Name);
    }

    // Why nothing can be made at a place, whatever would go there: the directories on the way to it.
    public static ToolErrorResult? NoWayTo(DiskEnd destination, bool createDirectories)
    {
        var parent = Path.GetDirectoryName(destination.Path);
        return NearestThere(parent) is { } nearest && !Directory.Exists(nearest)
            ? Invalid($"'{destination.Name}' cannot be made: part of its path is a file.")
            : createDirectories || Directory.Exists(parent)
                ? null
                : ToolError.Result(ToolError.Codes.NotFound, $"The directory of '{destination.Name}' does not exist.");
    }

    private static ToolErrorResult Invalid(string message, string? hint = null) =>
        ToolError.Result(ToolError.Codes.InvalidArgument, message, hint);

    public static string? NearestThere(string? path) =>
        path is null || Exists(path) ? path : NearestThere(Path.GetDirectoryName(path));

    // By where both really are, since a link can lead back inside. Of a link that is moved it is not asked: the link
    // goes, and what it leads to stays.
    private static bool LandsWithin(string source, bool isDirectory, string destination) =>
        (isDirectory || !IsLink(source)) && new PathJail(source).PhysicallyContains(destination);

    // On a disk that ignores case the source answers to its new spelling as well, and a rename that changes only the
    // case is no clash with itself.
    private static bool IsTaken(string source, string destination) =>
        Exists(destination)
        && !(source.Equals(destination, StringComparison.OrdinalIgnoreCase)
             && !Entries(Path.GetDirectoryName(destination)!).Contains(destination, StringComparer.Ordinal));

    // The first name two merged directories both hold for things of a different kind, or that would have something
    // written over itself: the source, which raising a directory into the one around it can, or the file a link leads
    // to, whose place the link would take. An entry's own name is a hint's to say, never a message's: its caller named
    // the two ends alone.
    private static ToolErrorResult? Clash(
        string from, bool fromDirectory, DiskEnd to, bool toDirectory, DiskEnd source, DiskEnd destination)
    {
        if (fromDirectory != toDirectory)
        {
            var taken = OfAnotherKind(to.Name, toDirectory);
            return to == destination
                ? taken
                : ToolError.Result(
                    ToolError.Codes.AlreadyExists,
                    $"'{source.Name}' and '{destination.Name}' hold a file and a directory of one name, and neither can take the other's place.",
                    $"{taken.Message} {taken.Hint}");
        }

        if (!fromDirectory)
        {
            return LeadsTo(from, to.Path)
                ? Invalid(
                    $"'{source.Name}' is a link, or holds one, to what it would replace at '{destination.Name}': in its place it would lead to itself.",
                    $"It leads to '{to.Name}': remove the link first, or use another name.")
                : null;
        }

        return to.Path == source.Path
            ? Invalid($"'{source.Name}' holds a directory that would be written over '{source.Name}' itself.")
            : Entries(from)
                .Select(entry => (From: entry, To: Within(to, Path.GetFileName(entry))))
                .Where(pair => Exists(pair.To.Path))
                .Select(pair => Clash(
                    pair.From, IsDirectory(pair.From), pair.To, IsDirectory(pair.To.Path), source, destination))
                .FirstOrDefault(clash => clash is not null);
    }

    // Hop by hop, since the place to be taken may be a link on the way as well as where the last one ends. As many as
    // Linux itself follows.
    private static bool LeadsTo(string link, string place)
    {
        var there = PathJail.EntryAt(place);
        var at = PathJail.EntryAt(link);
        for (var hops = 0; hops < 40 && at is not null && LinkTarget(at) is { } target; hops++)
        {
            at = PathJail.EntryAt(Path.GetFullPath(target, Path.GetDirectoryName(at)!));
            if (at == there)
            {
                return true;
            }
        }

        return false;
    }

    private static DiskEnd Within(DiskEnd directory, string name) =>
        new(Path.Combine(directory.Path, name), $"{directory.Name.TrimEnd('/')}/{name}");

    // Past the refusals only the disk itself can fail it. Where nothing landed that is the disk's answer; where the
    // destination holds some of it, that is.
    private static FsResult<T> Attempt<T>(DiskEnd source, DiskEnd destination, string done, Func<Landed, T> transfer) where T : class
    {
        var landed = new Landed();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination.Path)!);
            return new FsResult<T>.Ok(transfer(landed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var said = source.Retold(ex) ?? destination.Retold(ex);
            return landed.Any && Exists(destination.Path)
                ? FsError.Fail<T>(
                    ToolError.Codes.PartialSuccess,
                    $"'{source.Name}' was only partly {done} to '{destination.Name}'.",
                    $"{said} Compare the two before going on: nothing that did not arrive was removed.".TrimStart())
                : FsError.Fail<T>(ToolError.CodeFor(ex), $"'{source.Name}' was not {done} to '{destination.Name}'.", said);
        }
    }

    // Whether anything of a transfer has reached its destination. A step that fails is judged by what it left there,
    // since what stopped it does not tell whether it had begun.
    private sealed class Landed
    {
        public bool Any { get; private set; }

        public void By(string destination, Action step)
        {
            var before = Seen(destination);
            try
            {
                step();
            }
            finally
            {
                Any |= Seen(destination) != before;
            }
        }

        private static (bool There, long Length, DateTime Written) Seen(string path) =>
            new FileInfo(path) is { Exists: true } file ? (true, file.Length, file.LastWriteTimeUtc) : (Exists(path), 0, default);
    }

    private static void MoveInto(string source, string destination, Landed landed)
    {
        if (!IsTaken(source, destination))
        {
            Relocate(source, destination, landed);
        }
        else if (IsDirectory(source))
        {
            Entries(source).ToList().ForEach(entry => MoveInto(entry, Path.Combine(destination, Path.GetFileName(entry)), landed));
            Directory.Delete(source);
        }
        else if (IsLink(source) || IsLink(destination))
        {
            landed.By(destination, () => Delete(destination));
            Relocate(source, destination, landed);
        }
        else
        {
            landed.By(destination, () => File.Move(source, destination, overwrite: true));
        }
    }

    // Where nothing was, nothing is left by a copy that failed: half of it would read as the whole.
    private static long CopyWhole(string source, string destination, Landed landed, Func<string, string, Landed, long> copy)
    {
        var merging = Exists(destination);
        try
        {
            return copy(source, destination, landed);
        }
        catch (Exception) when (!merging && Exists(destination))
        {
            Delete(destination);
            throw;
        }
    }

    private static long CopyEntry(string source, string destination, Landed landed)
    {
        if (LinkTarget(source) is not { } target)
        {
            return CopyContent(source, destination, landed);
        }

        if (Exists(destination))
        {
            landed.By(destination, () => Delete(destination));
        }

        landed.By(destination, () => _ = Directory.Exists(source)
            ? Directory.CreateSymbolicLink(destination, target)
            : File.CreateSymbolicLink(destination, target));
        return 0;
    }

    private static long CopyContent(string source, string destination, Landed landed)
    {
        if (Directory.Exists(source))
        {
            landed.By(destination, () => Directory.CreateDirectory(destination));
            return Entries(source).Sum(entry => CopyEntry(entry, Path.Combine(destination, Path.GetFileName(entry)), landed));
        }

        // Onto a link a copy would write through it, to wherever it leads.
        if (IsLink(destination))
        {
            landed.By(destination, () => Delete(destination));
        }

        landed.By(destination, () => File.Copy(source, destination, overwrite: true));
        return new FileInfo(destination).Length;
    }

    // A link itself, never what it leads to.
    private static void Delete(string path)
    {
        if (!Directory.Exists(path) || (IsLink(path) && !OperatingSystem.IsWindows()))
        {
            File.Delete(path);
        }
        else
        {
            Directory.Delete(path, recursive: !IsLink(path));
        }
    }

    // Read to its end at once: a merge changes what it walks.
    private static string[] Entries(string directory) =>
        [.. Directory.GetFileSystemEntries(directory).Where(entry => !ArrivingFiles.IsOne(Path.GetFileName(entry.AsSpan())))];

    private static bool Exists(string path) => Path.Exists(path) || IsLink(path);

    private static bool IsDirectory(string path) => Directory.Exists(path) && !IsLink(path);

    private static bool IsLink(string path) => LinkTarget(path) is not null;

    private static string? LinkTarget(string path) =>
        (Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path)).LinkTarget;

    // What a rename answers between two disks: EXDEV, and on Windows ERROR_NOT_SAME_DEVICE or, between two drive
    // letters, no number at all.
    public static bool IsAnotherDisk(IOException ex, string source, string destination) =>
        OperatingSystem.IsWindows()
            ? (ex.HResult & 0xFFFF) == 17
              || !string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase)
            : ex.HResult == AcrossDevices;
}