using Microsoft.Win32.SafeHandles;

namespace Domain.Tools.Files;

// A file kept aside, put whole in its place or not at all. What is being written is noted beside the kept file for as
// long as that takes: a server killed at it leaves the note, and the next one undoes by it what the first had done.
public static class WholeFile
{
    // What a kept file's name ends with for the note, and for what the place held.
    private const string Note = ".halfway";
    private const string Before = ".before";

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
    public static FileStream Written(string path) => new(path, FileMode.Open, FileAccess.Write, Shared, bufferSize: 0);

    public static bool IsHalfway(string kept) => File.Exists(NoteOf(kept));

    // Every note among the files kept in a directory, but one whose server is still at work, which holds it open. What
    // cannot be undone yet is left for the next time.
    public static void UndoHalves(IEnumerable<string> kept) =>
        kept.Where(file => file.EndsWith(Note, StringComparison.Ordinal)).ToList().ForEach(note =>
        {
            try
            {
                using (var held = new FileStream(note, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var said = new StreamReader(held))
                {
                    Undo(note[..^Note.Length], said.ReadToEnd());
                }

                Settle(note[..^Note.Length]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        });

    private static void Undo(string file, string written)
    {
        if (ArrivingFiles.IsOne(Path.GetFileName(written.AsSpan())))
        {
            // Not without a look: it fails where the directory is gone too.
            if (File.Exists(written))
            {
                File.Delete(written);
            }
        }
        else if (written.Length > 0)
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

    // Made in its own directory, which gives it the group and the access any file made there gets, and named once whole.
    private static void PutNew(string file, string place)
    {
        var beside = ArrivingFiles.Beside(Path.GetDirectoryName(place)!);
        try
        {
            using var _ = Noted(file, beside);
            Copy(file, beside);
            DiskTransfer.Rename(beside, place);
        }
        finally
        {
            File.Delete(beside);
            Settle(file);
        }
    }

    // Never replaced by another file: whose it is, its group, its access list and its label stay its own, none of which
    // can be asked from here to be given to another, and a program that has it open keeps it.
    private static void WriteOver(string file, string place)
    {
        using var there = Written(place);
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
        try
        {
            Fill(there, file);
        }
        catch (Exception refused)
        {
            try
            {
                Fill(there, file + Before);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new HalfWrittenException(refused);
            }

            throw;
        }
    }

    // Of a file that is gone there is nothing to put back. One whose directory is gone too may be on a disk that is away,
    // which fails and is tried again.
    private static bool PutBack(string file, string place)
    {
        var cutShort = (File.Exists(place) || !Directory.Exists(Path.GetDirectoryName(place))) && IsCutShort(place, file);
        if (cutShort)
        {
            using var there = Written(place);
            Fill(there, file + Before);
        }

        return cutShort;
    }

    // Whether a place holds what only a write cut short leaves there, each byte the new file's or the old one's. A file
    // somebody changed since is theirs, and one sent again and there whole is not to be undone.
    private static bool IsCutShort(string place, string file)
    {
        using var there = Read(place);
        using var sent = Read(file);
        using var old = Read(file + Before);
        var isWhole = there.Length == sent.Length;
        for (int read; (read = there.ReadByte()) != -1;)
        {
            var isSent = read == sent.ReadByte();
            if (read != old.ReadByte() && !isSent)
            {
                return false;
            }

            isWhole &= isSent;
        }

        return !isWhole;
    }

    private static string NoteOf(string kept) => Path.ChangeExtension(kept, Note);

    // Held open for as long as what it names is being written, which a server that was killed no longer does.
    private static FileStream Noted(string file, string written)
    {
        var note = new FileStream(file + Note, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        note.Write(System.Text.Encoding.UTF8.GetBytes(written));
        note.Flush();
        return note;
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

// Neither the new file nor what was there before could be written in its place. Both are still beside each other where the
// file was kept, for WholeFile.UndoHalves to try again.
public sealed class HalfWrittenException(Exception refused) : IOException(refused.Message, refused);