using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Domain.Tools.Files;

// A file kept aside, put whole in its place or not at all. What is being written is noted beside the kept file for as
// long as that takes: a server killed at it leaves the note, and the next one undoes by it what the first had done. A file
// written over ends with a mark meanwhile, which goes with the last step: that, and nothing else it holds, says it is half
// written, since whoever changed it since has the last word.
public static class WholeFile
{
    // What a kept file's name ends with for the note, for the note until it is written, and for what the place held.
    private const string Note = ".halfway";
    private const string Unwritten = ".unwritten";
    private const string Before = ".before";

    // Nobody else opens a file held so, and it can be renamed, which Windows has to be asked for.
    private static readonly FileShare _held = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None;

    // Whatever another program has a file open for, it is no reason not to write what the file holds.
    private const FileShare Shared = FileShare.ReadWrite | FileShare.Delete;

    // The places something is being put in now, by a name two spellings of one share where the disk ignores case.
    private static readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

    // False where a file is there that it may not replace. Fails with the place as it was, or as a HalfWrittenException.
    public static bool Put(string file, string place, bool overwrite) => Alone(place, () =>
    {
        if (!File.Exists(place))
        {
            PutNew(file, place);
            return true;
        }

        if (overwrite)
        {
            WriteOver(file, place);
        }

        return overwrite;
    });

    // Unbuffered, so that a write the disk refused is not tried again with whatever is written next.
    private static FileStream Written(string path) => new(path, FileMode.Open, FileAccess.Write, Shared, bufferSize: 0);

    // Null where another user owns a file and lets nobody else write into it, as a command's are in a sandbox: what it
    // copies or unpacks keeps the 0644 it came with. Another may still be put in its place, where its directory is ours to
    // write in. One its owner may not write either is marked read-only, and refused.
    private static FileStream? WrittenInto(string place)
    {
        try
        {
            return Written(place);
        }
        catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows() && File.GetUnixFileMode(place).HasFlag(UnixFileMode.UserWrite))
        {
            return null;
        }
    }

    // Fails as writing over the file would, but for what putting another in its place would (see WrittenInto): then false.
    public static bool IsWrittenInto(string place)
    {
        using var there = WrittenInto(place);
        return there is not null;
    }

    public static bool IsHalfway(string kept) => File.Exists(NoteOf(kept));

    // Every note among the files kept in a directory, but one whose server is still at work, which holds it open. What
    // cannot be undone yet is left for the next time.
    public static void UndoHalves(IEnumerable<string> kept) =>
        kept.Where(file => file.EndsWith(Note, StringComparison.Ordinal)).ToList().ForEach(note =>
        {
            var file = note[..^Note.Length];
            try
            {
                using (var held = new FileStream(note, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var said = new StreamReader(held))
                {
                    Undo(file, said.ReadToEnd());
                }

                Settle(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        });

    private static void Undo(string file, string written)
    {
        // Empty where the machine went down before the disk had what the note says.
        if (written.Length > 0 && !Directory.Exists(Path.GetDirectoryName(written)))
        {
            throw new DirectoryNotFoundException("Its disk may be away.");
        }

        // Not where a link that came there since leads: that place nobody judged.
        if (!File.Exists(written) || PathJail.LandingOf(written) != written)
        {
            return;
        }

        if (ArrivingFiles.IsOne(Path.GetFileName(written.AsSpan())))
        {
            File.Delete(written);
        }
        else
        {
            Alone(written, () => PutBack(file, written));
        }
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

    private static void PutNew(string file, string place) =>
        PutBeside(file, place, beside => DiskTransfer.Rename(beside, place));

    private static void Replace(string file, string place) => PutBeside(file, place, beside =>
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(beside, SharedAsItsDirectory(place));
        }

        File.Move(beside, place, overwrite: true);
    });

    // The mode of the file there, and for the group what its owner may do where the directory is the group's to write in:
    // the new file is ours, and whose it was has to go on writing it.
    [UnsupportedOSPlatform("windows")]
    private static UnixFileMode SharedAsItsDirectory(string place)
    {
        const UnixFileMode owners = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode everybodys = owners
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        var mode = File.GetUnixFileMode(place) & everybodys;
        return File.GetUnixFileMode(Path.GetDirectoryName(place)!).HasFlag(UnixFileMode.GroupWrite)
            ? mode | (UnixFileMode)((int)(mode & owners) >> 3)
            : mode;
    }

    // Made in its own directory, which gives it the group and the access any file made there gets, and named once whole.
    private static void PutBeside(string file, string place, Action<string> name)
    {
        var beside = ArrivingFiles.Beside(Path.GetDirectoryName(place)!);
        try
        {
            using var _ = Noted(file, beside);
            Copy(file, beside);
            name(beside);
        }
        finally
        {
            // Asked of a directory that is closed, a file that never was cannot be deleted either.
            if (File.Exists(beside))
            {
                File.Delete(beside);
            }

            Settle(file);
        }
    }

    // Replaced by another file only where it cannot be written into: whose it is, its group, its access list and its label
    // stay its own, none of which can be asked from here to be given to another, and a program that has it open keeps it.
    private static void WriteOver(string file, string place)
    {
        using var there = WrittenInto(place);
        if (there is null)
        {
            Replace(file, place);
            return;
        }

        if (there.SafeFileHandle.Type != FileHandleType.RegularFile)
        {
            Pour(file, there);
            return;
        }

        try
        {
            Copy(place, file + Before);
            using var _ = Noted(file, place);
            Change(there, file);
        }
        catch (Exception ex) when (ex is not HalfWrittenException)
        {
            Settle(file);
            throw;
        }

        Settle(file);
    }

    private static void Change(FileStream there, string file)
    {
        var isMarked = false;
        try
        {
            // Past the end of both, so that neither is ever written over it.
            there.Position = Math.Max(there.Length, new FileInfo(file).Length);
            there.Write(MarkOf(file, there.Position));
            isMarked = true;
            Fill(there, file);
        }
        catch (Exception refused)
        {
            try
            {
                Fill(there, file + Before);
            }
            catch (Exception) when (isMarked)
            {
                throw new HalfWrittenException(refused);
            }

            throw;
        }
    }

    // With where it is, so that it is a mark no more once the file is longer or shorter than it was left.
    private static byte[] MarkOf(string file, long at) =>
        System.Text.Encoding.UTF8.GetBytes($"\n{ArrivingFiles.Name} {Path.GetFileName(file)} {at:D19}\n");

    private static bool PutBack(string file, string place)
    {
        using var there = new FileStream(place, FileMode.Open, FileAccess.ReadWrite, Shared, bufferSize: 0);
        var isHalf = there.SafeFileHandle.Type == FileHandleType.RegularFile && IsMarked(there, file);
        if (isHalf)
        {
            Fill(there, file + Before);
        }

        return isHalf;
    }

    private static bool IsMarked(FileStream there, string file)
    {
        var end = new byte[MarkOf(file, 0).Length];
        var at = there.Length - end.Length;
        there.Position = Math.Max(at, 0);
        return there.ReadAtLeast(end, end.Length, throwOnEndOfStream: false) == end.Length && end.SequenceEqual(MarkOf(file, at));
    }

    private static string NoteOf(string kept) => Path.ChangeExtension(kept, Note);

    // Held open for as long as what it names is being written, which a server that was killed no longer does. A file is
    // there an instant before it is held, so it has the note's name only once it is: whoever looks for notes just then
    // held it first, and the file was refused.
    private static FileStream Noted(string file, string written)
    {
        var note = new FileStream(file + Unwritten, FileMode.CreateNew, FileAccess.Write, _held);
        try
        {
            note.Write(System.Text.Encoding.UTF8.GetBytes(written));
            note.Flush();
            DiskTransfer.Rename(file + Unwritten, file + Note);
            return note;
        }
        catch
        {
            note.Dispose();
            File.Delete(file + Unwritten);
            throw;
        }
    }

    // The note first: without what the place held it could be undone no more.
    private static void Settle(string file)
    {
        File.Delete(file + Note);
        File.Delete(file + Before);
    }

    // Cut to its length only at the end: a disk that fills on the way still has the room of what was there, to put back.
    private static void Fill(FileStream there, string with)
    {
        there.Position = 0;
        Pour(with, there);
        there.SetLength(there.Position);
    }

    private static void Copy(string from, string to)
    {
        using var made = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Pour(from, made);
    }

    private static void Pour(string from, Stream into)
    {
        using var source = Read(from);
        source.CopyTo(into);
    }

    private static FileStream Read(string path) => new(path, FileMode.Open, FileAccess.Read, Shared);
}

// Neither the new file nor what was there before could be written in its place. What was there is still where the new one
// was kept, for WholeFile.UndoHalves to try again.
public sealed class HalfWrittenException(Exception refused) : IOException(refused.Message, refused);