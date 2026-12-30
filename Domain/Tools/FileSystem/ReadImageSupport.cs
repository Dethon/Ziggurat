using Domain.Agents;
using Domain.Contracts;

namespace Domain.Tools.FileSystem;

// What file_read needs in order to show the model an image, in one record because every part of it
// is answered per turn rather than per tool set: which conversation and tool call the bytes are
// keyed by, what the model this turn actually resolved to may be shown, and where the bytes go.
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

    // What the turn's model may be shown.
    public Func<ModelInputs> Inputs { get; init; } = () => ModelInputs.Everything();

    public Func<long> MaxBytes { get; init; } = () => DefaultMaxBytes;

    // A video is watched through a reader that makes a stretch of it small, and that says how large a
    // file it reads; a host with none answers that it cannot show videos.
    public IMediaReader? Videos { get; init; }

    // An audio file the same way, through a reader of its own with a longer window.
    public IMediaReader? Audio { get; init; }

    // Who writes sound down for a turn whose model is not played it; null where nobody may be asked.
    public Func<ISoundListener?> Listener { get; init; } = () => null;

    // What this one read asks of whoever writes the sound down, beside what is in it: null for nothing.
    public string? ListenFor { get; init; }

    // Whether the turn's model can be given a sound at all, played or written down.
    public bool GivesSound() => Inputs().Audio || Listener() is not null;

    // A PDF is sent as it is, once a reader has checked it opens and counted its pages; a host with none
    // answers that it cannot show PDFs.
    public IDocumentReader? Documents { get; init; }

    // Which HTML pages shown to the person a chat can draw; a host with none shows every one as a file.
    public IVisualReader? Visuals { get; init; }
}