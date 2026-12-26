namespace Domain.Agents;

// Where an image came from, which decides only what its note tells the model to do to see it
// again. Everything else about a read image is the same either way.
internal enum ReadImageOrigin
{
    Mount,
    Page,

    // A picture of the page itself: no ref to ask for again, only another screenshot to take.
    Screenshot,

    // A stretch of a video file the model read: a clip under the call id, its stills after it.
    Video,

    // A stretch of a recording the model read: a clip under the call id, nothing else.
    Audio,

    // A PDF the model read, whole, under the call id.
    Document
}

// Where a read video's or recording's stretch sits in the file, and a video's stills: what it is
// labelled and weighed by.
internal sealed record ReadMediaWindow(double From, double To, int Stills, long StillBytes)
{
    public IReadOnlyList<double>? StillSeconds { get; init; }

    // A video's sound kept apart, to be played beside its stills.
    public long SoundBytes { get; init; }

    // Its sound is in the envelope already, written down.
    public bool Heard { get; init; }
}

// One image a tool result promised the model, and what to name if the bytes cannot be found — a
// mount path, or the label the page's entry gave the picture. Its size is the envelope's, what the
// picture cap weighs it by; an envelope naming none weighs nothing. Its media type is the envelope's too,
// what a copy of it shown to a person is kept as. Its number is its place in an answer that shows several.
internal sealed record ReadImageReference(
    string CallId, string Name, ReadImageOrigin Origin, int Number = 0, long SizeBytes = 0, string? MediaType = null,
    ReadMediaWindow? Window = null, int Pages = 0)
{
    // A call can answer with several of a page's pictures, and reads one file off a mount.
    public string Key => Origin is ReadImageOrigin.Page or ReadImageOrigin.Screenshot
        ? ReadImageKey.Numbered(CallId, Number)
        : ReadImageKey.File(CallId);

    public IEnumerable<string> StillKeys => Enumerable.Range(0, Window?.Stills ?? 0).Select(index => ReadImageKey.Numbered(CallId, index));

    public string SoundKey => ReadImageKey.Sound(CallId);

    // Everything of it that rests in the store.
    public IEnumerable<string> Keys => [Key, .. StillKeys, .. Window is { SoundBytes: > 0 } ? [SoundKey] : Array.Empty<string>()];

    // A video read for a model that sees only pictures made its stills alone: its envelope names no clip.
    public bool StillsAlone => Origin == ReadImageOrigin.Video && SizeBytes == 0;
}