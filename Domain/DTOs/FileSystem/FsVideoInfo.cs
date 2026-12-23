namespace Domain.DTOs.FileSystem;

// What a video file says of itself: its length, its size as it is watched (a phone held upright films
// sideways and says so), how many frames a second, and whether there is anything to hear. What it does not
// say, or not where it was looked for, is left out; a file of sound alone has no picture's size.
public sealed record FsVideoInfo
{
    public double? DurationSeconds { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? FramesPerSecond { get; init; }
    public required bool HasSound { get; init; }
}