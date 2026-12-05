using JetBrains.Annotations;

namespace Domain.DTOs.WebChat;

// What the browser is handed so it can put bytes on the upload store. Short-lived and scoped to
// one topic: a public hostname must not mean public disk.
[PublicAPI]
public record UploadTicket(string Token, DateTimeOffset ExpiresAt);

// The same idea on the way back out. Downloads are minted when the transcript renders an
// attachment rather than published as a long-lived URL anyone holding it could read.
[PublicAPI]
public record DownloadTicket(string Token, DateTimeOffset ExpiresAt);

// A minted download, as the browser uses it: the path to fetch and when it stops working.
[PublicAPI]
public record AttachmentDownload(string Url, DateTimeOffset ExpiresAt);

// Permission to turn one recording into words. Space-scoped rather than topic-scoped, because a
// dictation produces composer text and must not force a conversation into existence.
[PublicAPI]
public record DictationTicket(string Token, DateTimeOffset ExpiresAt);

// What comes back: the words, and nothing else. There is no reference, because there is nothing
// stored to refer to.
[PublicAPI]
public record DictationTranscript(string Text);

// What the composer needs to refuse a file as it is picked, rather than after it uploads — plus
// the two numbers a dictation obeys, so changing either needs no new JavaScript shipped.
//
// AllowedMediaTypes is read only by a client installed before any kind of file was accepted, which
// refuses every type the list does not name and fails on no list at all; it is always
// InstalledClientMediaTypes, so such a client keeps working as it did until it updates.
[PublicAPI]
public record AttachmentLimits(
    long MaxBytesPerFile,
    int MaxFilesPerMessage,
    IReadOnlyList<string> AllowedMediaTypes,
    int MaxDictationMs = AttachmentLimits.DefaultMaxDictationMs,
    int MinDictationMs = AttachmentLimits.DefaultMinDictationMs)
{
    public static IReadOnlyList<string> InstalledClientMediaTypes { get; } =
        ["image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf"];

    // What a client obeys when the server has not answered yet. Named rather than repeated, so the
    // wire default and the client's own fallback cannot drift apart.
    public const int DefaultMaxDictationMs = 120_000;
    public const int DefaultMinDictationMs = 400;
}