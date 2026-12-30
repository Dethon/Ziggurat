namespace Domain.DTOs.Voice;

public record AudioChunk
{
    public required ReadOnlyMemory<byte> Data { get; init; }
    public required AudioFormat Format { get; init; }
    public TimeSpan Timestamp { get; init; }

    public TimeSpan Duration
    {
        get
        {
            var bytesPerSecond = Format.SampleRateHz * Format.SampleWidthBytes * Format.Channels;
            return bytesPerSecond <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)Data.Length / bytesPerSecond);
        }
    }
}