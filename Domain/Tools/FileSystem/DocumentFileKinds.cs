namespace Domain.Tools.FileSystem;

// Which files file_read sends as a document: by extension alone, as every other read is, and only a PDF
// — the one document every model that reads files takes as it is.
public static class DocumentFileKinds
{
    public const string Pdf = "application/pdf";

    public static string? MediaTypeFor(string path) =>
        Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? Pdf : null;

    // A PDF's header, which may follow up to a kilobyte of anything else (the format allows it).
    public static bool LooksLikePdf(ReadOnlySpan<byte> bytes) =>
        bytes[..Math.Min(bytes.Length, 1024)].IndexOf("%PDF-"u8) >= 0;
}