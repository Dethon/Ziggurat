using System.Buffers.Binary;

namespace Domain.Agents;

// A picture as its file holds it, whatever its name says: which of the kinds a model is sent (ImageFileKinds) it is, and
// its longer side in pixels. None where it is of another kind, or ends before its picture does: a provider refuses the
// whole request over such a one, and every later one of its conversation, which holds it still.
internal sealed record PictureFile(string MediaType, int Edge)
{
    public static PictureFile? Of(ReadOnlySpan<byte> file) => file switch
    {
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => As("image/png", Png(file)),
        _ when file.StartsWith("GIF8"u8) => As("image/gif", Gif(file)),
        _ when file.StartsWith("RIFF"u8) => As("image/webp", Webp(file)),
        [0xFF, 0xD8, ..] => As("image/jpeg", Jpeg(file)),
        _ => null
    };

    private static PictureFile? As(string mediaType, int? edge) => edge is { } found ? new PictureFile(mediaType, found) : null;

    // Chunk after chunk, each stating its own length, to the one that ends the picture.
    private static int? Png(ReadOnlySpan<byte> file)
    {
        for (long at = 8; at + 12 <= file.Length; at += 12L + BinaryPrimitives.ReadUInt32BigEndian(file[(int)at..]))
        {
            if (file[((int)at + 4)..].StartsWith("IEND"u8))
            {
                return file.Length < 24
                    ? null
                    : Math.Max(BinaryPrimitives.ReadInt32BigEndian(file[16..]), BinaryPrimitives.ReadInt32BigEndian(file[20..]));
            }
        }

        return null;
    }

    // Block after block to the trailer: an extension or a frame, each a run of parts that state their own length and end
    // on an empty one.
    private static int? Gif(ReadOnlySpan<byte> file)
    {
        if (file.Length < 13)
        {
            return null;
        }

        var at = 13 + ColoursIn(file[10]);
        while (at + 10 < file.Length && file[at] is 0x21 or 0x2C)
        {
            at += file[at] == 0x21 ? 2 : 11 + ColoursIn(file[at + 9]);
            while (at < file.Length && file[at] != 0)
            {
                at += 1 + file[at];
            }

            at++;
        }

        return at < file.Length && file[at] == 0x3B
            ? Math.Max(BinaryPrimitives.ReadUInt16LittleEndian(file[6..]), BinaryPrimitives.ReadUInt16LittleEndian(file[8..]))
            : null;
    }

    private static int ColoursIn(byte packed) => (packed & 0x80) == 0 ? 0 : 3 << ((packed & 7) + 1);

    // Its length is stated at its start. Three layouts under one name, told apart by the first chunk: with extras (VP8X)
    // and lossless (VP8L) each side is stated less one.
    private static int? Webp(ReadOnlySpan<byte> file)
    {
        if (file.Length < 30 || BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) + 8L > file.Length)
        {
            return null;
        }

        var chunk = file[12..16];
        if (chunk.SequenceEqual("VP8X"u8))
        {
            return Math.Max(
                BinaryPrimitives.ReadInt32LittleEndian(file[24..]) & 0xFFFFFF,
                BinaryPrimitives.ReadInt32LittleEndian(file[26..]) >>> 8) + 1;
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            var sides = BinaryPrimitives.ReadInt32LittleEndian(file[21..]);
            return Math.Max(sides & 0x3FFF, (sides >>> 14) & 0x3FFF) + 1;
        }

        return chunk.SequenceEqual("VP8 "u8)
            ? Math.Max(
                BinaryPrimitives.ReadUInt16LittleEndian(file[26..]) & 0x3FFF,
                BinaryPrimitives.ReadUInt16LittleEndian(file[28..]) & 0x3FFF)
            : null;
    }

    // Segment after segment, each stating its own length, past the one that starts a frame (SOF) to the scan, which runs
    // to the end mark: inside a scan no 0xFF is followed by anything that could be taken for it.
    private static int? Jpeg(ReadOnlySpan<byte> file)
    {
        int? edge = null;
        var at = 2;
        while (at + 9 <= file.Length && file[at] == 0xFF)
        {
            var marker = file[at + 1];
            if (marker == 0xDA)
            {
                return file[at..].IndexOf([(byte)0xFF, (byte)0xD9]) < 0 ? null : edge;
            }

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                edge = Math.Max(
                    BinaryPrimitives.ReadUInt16BigEndian(file[(at + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(file[(at + 7)..]));
            }

            // 0xFF before a marker is padding, a byte at a time.
            at += marker == 0xFF ? 1 : 2 + BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
        }

        return null;
    }
}