using System.Buffers.Text;
using System.Runtime.CompilerServices;

namespace Domain.DTOs.FileSystem;

// One part of a file's bytes on its way to a mount, as fs_blob_write carries it.
public sealed record BlobPart(
    string Path, string ContentBase64, long Offset = 0, bool Overwrite = false, bool CreateDirectories = true)
{
    // What its writer calls the transfer it belongs to, so that two to one path at once are told apart. Null from an
    // agent older than the name, which never says that a part is the last either.
    public string? Transfer { get; init; }

    public bool Last { get; init; }

    // Whether the file is at its path once this part is taken.
    public bool Lands => Transfer is null || Last;

    // How much of the file has been sent with it.
    public long End => Offset + (Base64.IsValid(ContentBase64, out var bytes) ? bytes : 0);

    // A file whose whole content is in hand: its first part, and its last.
    public static BlobPart Whole(string path, byte[] content, bool overwrite, bool createDirectories) =>
        new(path, Convert.ToBase64String(content), 0, overwrite, createDirectories) { Transfer = Guid.NewGuid().ToString("N"), Last = true };

    // A file as its writer sends it: a part is held until the one after it is read, so the last one says so itself and
    // no source that breaks off ever has one. An empty file is one empty part.
    public static async IAsyncEnumerable<BlobPart> OfAsync(
        string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks, bool overwrite, bool createDirectories,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var held = new BlobPart(path, "", 0, overwrite, createDirectories) { Transfer = Guid.NewGuid().ToString("N") };
        long read = 0;
        await foreach (var chunk in chunks.WithCancellation(ct))
        {
            if (chunk.IsEmpty)
            {
                continue;
            }

            if (read > 0)
            {
                yield return held;
            }

            // Encoded at once: the source may fill the same buffer with its next chunk.
            held = held with { ContentBase64 = Convert.ToBase64String(chunk.Span), Offset = read };
            read += chunk.Length;
        }

        yield return held with { Last = true };
    }
}