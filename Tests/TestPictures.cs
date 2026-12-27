using System.Buffers.Binary;
using System.Text;

namespace Tests;

// Whole pictures, as a model may be sent one: a file cut short, or that is no picture, is never sent (PictureFile).
// Whole as their chunks go: the checksums, which nothing in this process reads, are zeros.
internal static class TestPictures
{
    // Its bytes differ from those of a picture saying anything else.
    public static byte[] Png(string saying = "", int width = 1) =>
    [
        0x89, .. "PNG\r\n"u8, 0x1A, (byte)'\n',
        .. Chunk("IHDR", [.. BigEndian(width), .. BigEndian(1), 8, 0, 0, 0, 0]),
        .. Chunk("tEXt", [.. "Comment\0"u8, .. Encoding.Latin1.GetBytes(saying)]),
        .. Chunk("IDAT", [0x78, 0x9C, 0x63, 0x60, 0x00, 0x00, 0x00, 0x02, 0x00, 0x01]),
        .. Chunk("IEND", [])
    ];

    public static byte[] Jpeg(string saying = "") =>
    [
        0xFF, 0xD8,
        0xFF, 0xFE, 0, (byte)(2 + saying.Length), .. Encoding.Latin1.GetBytes(saying),
        0xFF, 0xC0, 0, 11, 8, 0, 1, 0, 1, 1, 1, 0x11, 0,
        0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 63, 0, 0,
        0xFF, 0xD9
    ];

    private static byte[] Chunk(string name, byte[] data) =>
        [.. BigEndian(data.Length), .. Encoding.ASCII.GetBytes(name), .. data, 0, 0, 0, 0];

    private static byte[] BigEndian(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
}