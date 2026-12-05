namespace Domain.Tools.FileSystem;

// Which files file_read plays as audio: by extension alone, as a video is, and only the containers the
// reader opens (MP3, MP4/M4A, ADTS AAC, WAV, Ogg and FLAC: what phones, recorders and messengers write).
public static class AudioFileKinds
{
    public static string? MediaTypeFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".aac" => "audio/aac",
            ".wav" => "audio/wav",
            ".ogg" or ".oga" or ".opus" => "audio/ogg",
            ".flac" => "audio/flac",
            _ => null
        };
}