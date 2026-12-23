using System.Buffers.Binary;

namespace Domain.Agents;

// The longer side of a picture, in pixels, as its file states it: of the kinds a model is sent
// (ImageFileKinds). None where the file is another kind, or ends before it says.
internal static class PictureEdge
{
    public static int? Of(ReadOnlySpan<byte> picture) => picture switch
    {
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => Png(picture),
        _ when picture.StartsWith("GIF8"u8) => Gif(picture),
        _ when picture.StartsWith("RIFF"u8) => Webp(picture),
        [0xFF, 0xD8, ..] => Jpeg(picture),
        _ => null
    };

    private static int? Png(ReadOnlySpan<byte> picture) => picture.Length < 24
        ? null
        : Math.Max(BinaryPrimitives.ReadInt32BigEndian(picture[16..]), BinaryPrimitives.ReadInt32BigEndian(picture[20..]));

    private static int? Gif(ReadOnlySpan<byte> picture) => picture.Length < 10
        ? null
        : Math.Max(BinaryPrimitives.ReadUInt16LittleEndian(picture[6..]), BinaryPrimitives.ReadUInt16LittleEndian(picture[8..]));

    // Three layouts under one name, told apart by the first chunk: with extras (VP8X) and lossless (VP8L)
    // each side is stated less one.
    private static int? Webp(ReadOnlySpan<byte> picture)
    {
        if (picture.Length < 30)
        {
            return null;
        }

        var chunk = picture[12..16];
        if (chunk.SequenceEqual("VP8X"u8))
        {
            return Math.Max(
                BinaryPrimitives.ReadInt32LittleEndian(picture[24..]) & 0xFFFFFF,
                BinaryPrimitives.ReadInt32LittleEndian(picture[26..]) >>> 8) + 1;
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            var sides = BinaryPrimitives.ReadInt32LittleEndian(picture[21..]);
            return Math.Max(sides & 0x3FFF, (sides >>> 14) & 0x3FFF) + 1;
        }

        return chunk.SequenceEqual("VP8 "u8)
            ? Math.Max(
                BinaryPrimitives.ReadUInt16LittleEndian(picture[26..]) & 0x3FFF,
                BinaryPrimitives.ReadUInt16LittleEndian(picture[28..]) & 0x3FFF)
            : null;
    }

    // Segment after segment, each stating its own length, to the one that starts a frame (SOF).
    private static int? Jpeg(ReadOnlySpan<byte> picture)
    {
        var at = 2;
        while (at + 9 <= picture.Length && picture[at] == 0xFF)
        {
            var marker = picture[at + 1];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return Math.Max(
                    BinaryPrimitives.ReadUInt16BigEndian(picture[(at + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(picture[(at + 7)..]));
            }

            // 0xFF before a marker is padding, a byte at a time.
            at += marker == 0xFF ? 1 : 2 + BinaryPrimitives.ReadUInt16BigEndian(picture[(at + 2)..]);
        }

        return null;
    }
}