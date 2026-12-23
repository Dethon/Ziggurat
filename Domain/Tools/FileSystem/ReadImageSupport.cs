using Domain.Contracts;

namespace Domain.Tools.FileSystem;

// What file_read needs in order to show the model an image, in one record because every part of it
// is answered per turn rather than per tool set: which conversation and tool call the bytes are
// keyed by, whether the model this turn actually resolved to accepts images, and where the bytes go.
//
// Every per-turn part is a delegate rather than a value for the same reason FeatureConfig's
// conversation context is: a tool set is built once per session and a turn can override the model,
// so a captured answer would be the wrong one for exactly the turn that changed it. The
// conversation id is per turn too, and it must be the id the send will look the bytes up under —
// the one on the turn's own context, never one captured at build — or the two ends of the store
// can quietly disagree and every image hydrates to a miss.
//
// A host with no store hands null for Store and the tool answers honestly rather than failing —
// image reading is the part that degrades, and text reading is untouched.
public sealed record ReadImageSupport
{
    public const long DefaultMaxBytes = 15L * 1024 * 1024;

    // The one way to say "this host shows no images", so a caller cannot express it twice.
    public static ReadImageSupport None { get; } = new();

    public IReadImageStore? Store { get; init; }

    public Func<string?> CurrentCallId { get; init; } = () => null;

    public Func<string?> CurrentConversationId { get; init; } = () => null;

    public Func<bool> ModelAcceptsImages { get; init; } = () => true;

    public Func<long> MaxBytes { get; init; } = () => DefaultMaxBytes;

    // A video is watched through a reader that makes a stretch of it small, and that says how large a
    // file it reads; a host with none answers that it cannot show videos.
    public IMediaReader? Videos { get; init; }

    public Func<bool> ModelAcceptsVideo { get; init; } = () => true;

    // An audio file the same way, through a reader of its own with a longer window.
    public IMediaReader? Audio { get; init; }

    public Func<bool> ModelAcceptsAudio { get; init; } = () => true;

    // Who writes sound down for a turn whose model is not played it; null where nobody may be asked.
    public Func<ISoundListener?> Listener { get; init; } = () => null;

    // Whether the turn's model can be given a sound at all, played or written down.
    public bool GivesSound() => ModelAcceptsAudio() || Listener() is not null;

    // A PDF is sent as it is, once a reader has checked it opens and counted its pages; a host with none
    // answers that it cannot show PDFs.
    public IDocumentReader? Documents { get; init; }

    public Func<bool> ModelAcceptsDocuments { get; init; } = () => true;
}