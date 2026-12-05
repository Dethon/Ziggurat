using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Settings;

// What the operator gets to tune about attachments. All of it is generic and lives in
// appsettings.json — including StoragePath, which is where the store sits *inside* the container
// and is the same everywhere. What varies per deployment is the volume mounted there, which is
// the compose file's business rather than a setting.
public record AttachmentSettings
{
    public string StoragePath { get; init; } = "/data/uploads";

    public long MaxBytesPerFile { get; init; } = 25L * 1024 * 1024;

    public int MaxFilesPerMessage { get; init; } = 10;

    // Short on purpose: a ticket only has to survive the picking of one message's files.
    public int TicketTtlSeconds { get; init; } = 900;

    // Kinds a review copy keeps under a cap of its own (ADR 0046): the clip a channel sent the model,
    // so the review shows what a video model saw — Sugary's normalised H.264 MP4.
    public IReadOnlyList<string> ReviewCopyMediaTypes { get; init; } = ["video/mp4"];

    // A clip reaches the store as one store_attachment call, its bytes base64 in the body, and
    // Kestrel caps a request body at 30,000,000 bytes. 20 MiB is 27,962,028 bytes of base64, which
    // leaves the envelope room; a 20 s clip normalised to 540 lines runs a few MB.
    public long MaxReviewCopyClipBytes { get; init; } = 20L * 1024 * 1024;

    // The same limits as the wire DTO the browser asks for, so the endpoint and the composer refuse
    // from one set of numbers. No kind of file is refused (AttachmentRefusals).
    public AttachmentLimits Limits =>
        new(MaxBytesPerFile, MaxFilesPerMessage, AttachmentLimits.InstalledClientMediaTypes);
}