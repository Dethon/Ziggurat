namespace Domain.Tools.FileSystem;

// Which files file_read watches as a video: by extension alone, as an image is, and only the
// containers the reader opens (QuickTime/MP4 and Matroska/WebM, what phones and browsers record).
public static class VideoFileKinds
{
    public static string? MediaTypeFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            _ => null
        };
}