using System.Buffers;
using System.Text;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;

namespace Domain.Tools.Text;

// What tells a text file from any other is what it holds, never its name: a zero byte, which no text
// in an encoding these tools decode has. A list of names said it before, and every kind missing from
// it was text the agent could neither write nor read back (a study's icon.svg, kept as icon.xml).
//
// A list is still a mount owner's own choice of names (a vault's setting, an outpost's --ext), and it
// is asked before this is. No list and an empty one are opposites: none takes any name, an empty one
// takes nothing.
public static class TextFile
{
    // What a new file is written in.
    public static Encoding Unmarked { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    // As far as git looks before it calls a file binary.
    private const int SniffedBytes = 8_000;

    public static bool Admits(string[]? onlyExtensions, string path) =>
        onlyExtensions is null || onlyExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static string NotText(string path) => $"'{path}' is not text: it holds binary content.";

    public static bool HoldsBinary(ReadOnlySpan<byte> bytes) => !StartsWide(bytes) && bytes.Contains((byte)0);

    // A file opened to be read as text from its start, or null where its first bytes say it is none.
    //
    // Something that cannot be read from its start again is no file of text either, and is never
    // read at all: a mount rooted at a container's root walks /dev, where a terminal waits for a key.
    // (/dev/zero seeks, and its zeros say what it is.) A named pipe nobody writes to is not helped:
    // it waits in the open itself, and nothing managed tells one from a file beforehand.
    public static StreamReader? Open(string fullPath)
    {
        var stream = File.OpenRead(fullPath);
        var head = ArrayPool<byte>.Shared.Rent(SniffedBytes);
        try
        {
            if (!stream.CanSeek || HoldsBinary(head.AsSpan(0, stream.ReadAtLeast(head.AsSpan(0, SniffedBytes), SniffedBytes, throwOnEndOfStream: false))))
            {
                stream.Dispose();
                return null;
            }

            stream.Position = 0;
            return new StreamReader(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(head);
        }
    }

    // Bytes already held, as Open would read them; null where they are no text.
    public static string? Of(byte[] bytes)
    {
        if (HoldsBinary(bytes.AsSpan(0, Math.Min(bytes.Length, SniffedBytes))))
        {
            return null;
        }

        using var reader = new StreamReader(new MemoryStream(bytes));
        return reader.ReadToEnd();
    }

    public static bool HoldsText(string fullPath)
    {
        try
        {
            using var reader = Open(fullPath);
            return reader is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The whole of a file as text, for the one thing that writes it back from that text. So all of it
    // is looked at, not its start: binary anywhere in it would be written back damaged. And it has a
    // most, being held whole more than once while it is rewritten.
    public static FsResult<WholeText> Whole(string fullPath, string path)
    {
        if (PathJail.FileAt(fullPath).Length > TextEditTool.MaxEditBytes)
        {
            return FsError.Invalid<WholeText>(
                $"'{path}' is too large to edit as text: the most is {TextEditTool.MaxEditBytes / (1024 * 1024)} MB.");
        }

        var bytes = File.ReadAllBytes(fullPath);
        if (HoldsBinary(bytes))
        {
            return FsError.Invalid<WholeText>(NotText(path));
        }

        // The encoding asked for has no mark, so that one read out of the file is the file's own.
        using var reader = new StreamReader(new MemoryStream(bytes), Unmarked);
        var text = reader.ReadToEnd();
        var whole = new WholeText(text, reader.CurrentEncoding);

        // An old program's accents, half a character: read as no character at all, and written back so all over the file.
        return whole.With(text).AsSpan().SequenceEqual(bytes)
            ? new FsResult<WholeText>.Ok(whole)
            : FsError.Invalid<WholeText>(
                $"'{path}' is in an encoding that cannot be read here, so writing it back would damage it: only UTF-8, and UTF-16 or UTF-32 that say so, can be edited.");
    }

    // UTF-16 and UTF-32 are zero bytes through and through (a Windows machine's redirected output is
    // kept in the first), and the mark they open with is how the reader knows to decode them.
    private static bool StartsWide(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith<byte>([0xFF, 0xFE]) || bytes.StartsWith<byte>([0xFE, 0xFF]) || bytes.StartsWith<byte>([0, 0, 0xFE, 0xFF]);
}

// A file's text, and what it is kept in: its encoding, and with it whether it opens with a mark.
public sealed record WholeText(string Text, Encoding Encoding)
{
    public byte[] With(string text) => [.. Encoding.GetPreamble(), .. Encoding.GetBytes(text)];
}