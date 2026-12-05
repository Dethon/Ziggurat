using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// What a model has to accept for an attachment of that kind to be worth sending. A few kinds, not a
// media type list: capability belongs to the model, and providers describe it at this width.
[PublicAPI]
public enum AttachmentKind
{
    Image,
    Document,
    Video
}

[PublicAPI]
public static class AttachmentKinds
{
    public static IReadOnlyList<AttachmentKind> All { get; } =
        [AttachmentKind.Image, AttachmentKind.Document, AttachmentKind.Video];

    // What a file is called when nothing says what it is: a browser names no type for an extension it
    // does not know, and Telegram sometimes carries none. A reference always names one.
    public const string Bytes = "application/octet-stream";

    // Spelled the one way providers take, too, wherever a reference is made: some Android apps and Telegram
    // clients name a JPEG image/jpg or image/pjpeg.
    public static string OrBytes(string? mediaType) => string.IsNullOrWhiteSpace(mediaType) ? Bytes : Canonical(mediaType);

    // A reference stored before references were spelled one way still names its type as it was sent; asked
    // here, and when its bytes are sent, it is the photo it always was.
    public static string Canonical(string mediaType) => _jpegAliases.Contains(mediaType) ? "image/jpeg" : mediaType;

    public static bool IsImage(string? mediaType) => ForMediaType(mediaType) == AttachmentKind.Image;

    public static bool IsVideo(string? mediaType) => ForMediaType(mediaType) == AttachmentKind.Video;

    // A recording is no kind — no model is sent one as bytes; one it reads is played to it from a read —
    // but a chat plays it where it sits: the types recordings come in (file_read's AudioFileKinds, and
    // the MP3 a read is made into), under the names browsers give them too.
    public static bool IsRecording(string? mediaType) => mediaType is not null && _recordings.Contains(mediaType);

    // A kind is what a model may be sent as bytes, so a file of no kind — an archive, a spreadsheet, a
    // picture format no provider reads — is never sent, only landed in the sandbox and named. Pictures
    // are the four formats every provider takes (the same four ImageFileKinds reads off a mount): an
    // SVG or a HEIC sent as an image rejects the whole request, and every later one that still holds it.
    public static AttachmentKind? ForMediaType(string? mediaType) => mediaType is null ? null : Canonical(mediaType) switch
    {
        "application/pdf" => AttachmentKind.Document,
        var canonical when _pictures.Contains(canonical) => AttachmentKind.Image,
        var canonical when canonical.StartsWith("video/", StringComparison.OrdinalIgnoreCase) => AttachmentKind.Video,
        _ => null
    };

    private static readonly HashSet<string> _recordings = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio/mpeg",
        "audio/mp3",
        "audio/mp4",
        "audio/x-m4a",
        "audio/aac",
        "audio/wav",
        "audio/x-wav",
        "audio/wave",
        "audio/ogg",
        "audio/opus",
        "audio/flac",
        "audio/x-flac",
        "audio/webm"
    };

    private static readonly HashSet<string> _jpegAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpg",
        "image/pjpeg"
    };

    private static readonly HashSet<string> _pictures = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp"
    };
}