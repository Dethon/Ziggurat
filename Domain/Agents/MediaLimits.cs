namespace Domain.Agents;

// The most pictures, clips and PDF pages one request carries. Past any of them the oldest go as
// placeholders (MediaInView).
public sealed record MediaLimits
{
    public static MediaLimits Default { get; } = new();

    public int Pictures { get; init; } = 100;

    // A request is uploaded whole on every tool round, and each megabyte is waited for on each.
    public long PictureBytes { get; init; } = 20L * 1024 * 1024;

    // Clips of videos the model read, within the pictures' bytes: a long video read a stretch at a time
    // stacks one per round, and no provider's ceiling for that many has been measured.
    public long ReadClipBytes { get; init; } = 8L * 1024 * 1024;

    // Pages of PDFs the model read: each is sent whole, and Anthropic's strictest models take 100 in a
    // request, so no request carries more.
    public int ReadDocumentPages { get; init; } = 100;
}