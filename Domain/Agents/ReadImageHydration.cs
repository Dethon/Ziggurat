using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// The other half of hydration: putting bytes back where a reference sits, when the reference was put
// there by the model rather than by a person. It runs in the same pass, on the same message list, for
// the same reason — one distance rule, one placeholder shape.
//
// The bytes travel inside the tool result that answered the read: the Responses wire accepts content
// parts in a function call output, so the envelope is followed by the picture itself, in the one
// place the model already looks for the answer. Nothing else is added to the conversation, so there
// is no injected message to attribute, place, or exclude from anything. See docs/adr/0029.
internal static class ReadImageHydration
{
    // Which tool results in this message promised the model a picture. Recognised by the envelope's
    // own shape, which parses strictly, so no other tool's result can be mistaken for an image read
    // and no second message has to be consulted to identify one. An envelope that already said the
    // image was not shown is skipped: the tool refused for a reason that has not changed.
    //
    // Read once per message and handed on, because parsing it means serializing every tool result in
    // the message — a cost every send would otherwise pay again for every tool call in the history.
    public static IReadOnlyList<ReadImageReference> Reads(ChatMessage message) =>
        message.Role != ChatRole.Tool
            ? []
            : message.Contents
                .OfType<FunctionResultContent>()
                .SelectMany(result => Recognise(result.CallId, result.Result))
                .ToList();

    // Two envelopes, each strict about its own shape. Asked in turn rather than merged into one
    // looser parse: the filesystem envelope's strictness is what stops a result that merely carries
    // a path being mistaken for an image read, and a shape that admitted both would spend it.
    internal static IEnumerable<ReadImageReference> Recognise(string callId, object? result)
    {
        if (FsVideoReadResult.TryRead(result) is { Shown: true } video)
        {
            return [new ReadImageReference(callId, video.FilePath, ReadImageOrigin.Video,
                SizeBytes: video.ClipBytes ?? 0, MediaType: "video/mp4",
                Window: new ReadMediaWindow(video.FromSeconds ?? 0, video.ToSeconds ?? 0, video.Stills ?? 0, video.StillBytes ?? 0)
                {
                    StillSeconds = video.StillSeconds,
                    SoundBytes = video.SoundBytes ?? 0,
                    Heard = video.Heard is not null
                })];
        }

        // Before the image envelope, whose fields a document's include.
        if (FsDocumentReadResult.TryRead(result) is { Shown: true } document)
        {
            return [new ReadImageReference(callId, document.FilePath, ReadImageOrigin.Document,
                SizeBytes: document.SizeBytes ?? 0, MediaType: document.MediaType, Pages: document.Pages ?? 0)];
        }

        // Before the image envelope, whose fields a recording's include.
        if (FsAudioReadResult.TryRead(result) is { Shown: true } audio)
        {
            return [new ReadImageReference(callId, audio.FilePath, ReadImageOrigin.Audio,
                SizeBytes: audio.ClipBytes ?? 0, MediaType: "audio/mpeg",
                Window: new ReadMediaWindow(audio.FromSeconds ?? 0, audio.ToSeconds ?? 0, 0, 0))];
        }

        if (FsImageReadResult.TryRead(result) is { Shown: true } file)
        {
            return [new ReadImageReference(callId, file.FilePath, ReadImageOrigin.Mount, SizeBytes: file.SizeBytes ?? 0,
                MediaType: file.MediaType)];
        }

        // A page result can carry several envelopes: view_image takes a list, and the bridge joins
        // what it leaves behind into one text. Each envelope is one picture, indexed in the order
        // the bridge stored them.
        return PageImages(callId, result);
    }

    private static IEnumerable<ReadImageReference> PageImages(string callId, object? result)
    {
        var text = FlattenedText(result)
            ?? (result is JsonNode node ? node.ToJsonString() : null);
        if (text is null)
        {
            return PageImageResult.TryRead(result) is { Shown: true } single
                ? [new ReadImageReference(callId, single.Label, OriginOf(single), SizeBytes: single.SizeBytes ?? 0,
                    MediaType: single.MediaType)]
                : [];
        }

        // Every JSON-looking block in the joined text counts, in order, so an index matches the
        // key the bridge wrote under. Blocks that are not page-image envelopes -- the call's own
        // envelope leads every real result -- take a slot and no picture, exactly as they do on
        // the writing side. Counting only the image envelopes here would shift every key by one.
        return SplitEnvelopes(text)
            .Select((envelope, index) => (Envelope: envelope, Index: index))
            .Where(e => e.Envelope is { Shown: true })
            .Select(e => new ReadImageReference(
                callId, e.Envelope!.Label, OriginOf(e.Envelope), e.Index, e.Envelope.SizeBytes ?? 0, e.Envelope.MediaType))
            .ToList();
    }

    private static ReadImageOrigin OriginOf(PageImageResult envelope) =>
        envelope.Screenshot is true ? ReadImageOrigin.Screenshot : ReadImageOrigin.Page;

    // The text the bridge's Flatten left on the message, whichever shape carries it now. Live, a
    // multi-block result is a joined string and a single block stays the list it arrived in; after
    // the store's plain JsonSerializer round trip, both come back as a JsonElement — a string, or
    // an array of serialized text contents. Read each the way Flatten would have written it, or a
    // picture is recognised on the turn that fetched it and never again.
    private static string? FlattenedText(object? result) =>
        result as string
            ?? (result is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString() : null)
            ?? JoinedText(result)
            ?? JoinedElementText(result);

    private static string? JoinedText(object? result) =>
        result is IList<AIContent> contents && contents.All(c => c is TextContent)
            ? string.Join("\n\n", contents.OfType<TextContent>().Select(c => c.Text))
            : null;

    private static string? JoinedElementText(object? result) =>
        result is JsonElement { ValueKind: JsonValueKind.Array } contents
        && contents.EnumerateArray().All(IsSerializedTextContent)
            ? string.Join("\n\n", contents.EnumerateArray().Select(c => c.GetProperty("Text").GetString()))
            : null;

    private static bool IsSerializedTextContent(JsonElement content) =>
        content.ValueKind == JsonValueKind.Object
        && content.TryGetProperty("$type", out var type)
        && type.ValueEquals("text")
        && content.TryGetProperty("Text", out var text)
        && text.ValueKind == JsonValueKind.String;

    private static IEnumerable<PageImageResult?> SplitEnvelopes(string text) =>
        text.Split("\n\n")
            .Select(part => part.Trim())
            .Where(part => part.StartsWith('{'))
            .Select(part =>
            {
                try
                {
                    return PageImageResult.TryRead(JsonNode.Parse(part));
                }
                catch (JsonException)
                {
                    return null;
                }
            });

    // Where a page image's bytes rest. One call can answer with several pictures, so the index
    // within the call joins the call id that keys them all; a mount read is one image per call and
    // keeps the bare id. The bridge writes under the same rule.
    internal static string StoreKey(ReadImageReference read) =>
        read.Origin is ReadImageOrigin.Mount or ReadImageOrigin.Video or ReadImageOrigin.Audio or ReadImageOrigin.Document
            ? read.CallId
            : $"{read.CallId}#{read.Index}";

    // A video read's stills rest after its clip, by index.
    internal static IEnumerable<string> StillKeys(ReadImageReference read) =>
        Enumerable.Range(0, read.Window?.Stills ?? 0).Select(index => $"{read.CallId}#{index}");

    // And its sound, where it was kept apart from the picture.
    internal static string SoundKey(string callId) => $"{callId}#sound";

    // A video read for a model that sees only pictures made its stills alone: its envelope names no clip.
    internal static bool StillsAlone(ReadImageReference read) => read.Origin == ReadImageOrigin.Video && read.SizeBytes == 0;

    // The bytes a read's clip adds to the clips' own budget: only a clip sent as one.
    internal static long ClipWeight(ReadImageReference read, ModelInputs inputs) => read.Origin switch
    {
        ReadImageOrigin.Video when inputs.Video => read.SizeBytes,
        ReadImageOrigin.Video when inputs is { Images: true, Audio: true } => read.Window!.SoundBytes,
        ReadImageOrigin.Audio when inputs.Audio => read.SizeBytes,
        _ => 0
    };

    // The pages a read PDF adds to the request's page budget: only one sent.
    internal static int PageWeight(ReadImageReference read, ModelInputs inputs) =>
        read.Origin == ReadImageOrigin.Document && inputs.Documents ? read.Pages : 0;

    // What a read weighs against the request's caps, as the model this send resolved to is shown it:
    // a video model the clip, a picture model the stills (and their sound, if it hears), a model that sees neither nothing at all; a
    // recording to a model that hears, or a PDF to one that reads documents, weighs as one file of its
    // bytes, and to any other nothing.
    internal static (int Count, long Bytes) Weight(ReadImageReference read, ModelInputs inputs) => read.Origin switch
    {
        ReadImageOrigin.Document => inputs.Documents ? (1, read.SizeBytes) : (0, 0),
        ReadImageOrigin.Video => inputs.Video ? (1, read.SizeBytes)
            : inputs.Images ? (read.Window!.Stills, read.Window.StillBytes + (inputs.Audio ? read.Window.SoundBytes : 0))
            : (0, 0),
        ReadImageOrigin.Audio => inputs.Audio ? (1, read.SizeBytes) : (0, 0),
        _ => inputs.Images ? (1, read.SizeBytes) : (0, 0)
    };

    // One the model is never sent, however little else is in view: a PDF longer than its page budget, a
    // picture larger than its vendor takes.
    internal static bool TooLargeAlone(ReadImageReference read, MediaLimits limits) => read.Origin switch
    {
        ReadImageOrigin.Document => read.Pages > limits.ReadDocumentPages,
        ReadImageOrigin.Mount or ReadImageOrigin.Page or ReadImageOrigin.Screenshot => read.SizeBytes > limits.OnePictureBytes,
        _ => false
    };

    // The bytes of a read no send will ask for again. The store's own horizon bounds the rest.
    public static async Task ForgetAsync(ReadImageReference read, ReadImageContext context, CancellationToken ct)
    {
        var sound = read.Window is { SoundBytes: > 0 } ? new[] { SoundKey(read.CallId) } : [];
        foreach (var key in StillKeys(read).Prepend(StoreKey(read)).Concat(sound))
        {
            await context.ForgetAsync(key, ct);
        }
    }

    // A copy of the tool message whose promised results carry their bytes — or, where the bytes
    // cannot or must not travel, a placeholder appended to the envelope. The original message is
    // never touched: the copy is thrown away with the request, like everything hydration builds.
    public static async Task<ChatMessage> ExpandAsync(
        ChatMessage message,
        IReadOnlyList<ReadImageReference> reads,
        ReadImageContext context,
        Func<string, bool> withinCap,
        CancellationToken ct)
    {
        // Grouped rather than keyed one-to-one: a single view_image call can promise several
        // pictures, and they all answer under the same call id.
        var byCallId = reads.GroupBy(r => r.CallId).ToDictionary(g => g.Key, g => g.ToList());

        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            if (content is not FunctionResultContent result ||
                !byCallId.TryGetValue(result.CallId, out var group))
            {
                contents.Add(content);
                continue;
            }

            contents.Add(new FunctionResultContent(
                result.CallId, await RewriteAsync(result.Result, group, context, withinCap(result.CallId), ct)));
        }

        var copy = message.Clone();
        copy.Contents = contents;
        return copy;
    }

    private static async Task<object?> RewriteAsync(
        object? envelope,
        IReadOnlyList<ReadImageReference> reads,
        ReadImageContext context,
        bool withinCap,
        CancellationToken ct)
    {
        // The common case by far -- a mount read, or a call that asked for one picture -- keeps the
        // single-envelope shape the wire and the truncator already estimate correctly.
        if (reads.Count == 1)
        {
            return await RewriteOneAsync(envelope, reads[0], context, withinCap, ct);
        }

        // A loop because every iteration awaits the store, and the order the parts are appended in
        // is the order the model reads them.
        var parts = new List<AIContent> { new TextContent(EnvelopeText(envelope)) };
        foreach (var read in reads)
        {
            parts.Add(await PictureOrNoteAsync(read, context, withinCap, ct));
        }

        return parts;
    }

    private static async Task<object?> RewriteOneAsync(
        object? envelope,
        ReadImageReference read,
        ReadImageContext context,
        bool withinCap,
        CancellationToken ct)
    {
        if (read.Origin == ReadImageOrigin.Audio)
        {
            return await RewriteAudioAsync(envelope, read, context, withinCap, ct);
        }

        if (read.Origin == ReadImageOrigin.Document)
        {
            return await RewriteDocumentAsync(envelope, read, context, withinCap, ct);
        }

        if (read.Origin == ReadImageOrigin.Video)
        {
            return await RewriteVideoAsync(envelope, read, context, withinCap, ct);
        }

        return await PictureOrNoteAsync(read, context, withinCap, ct) switch
        {
            TextContent note => $"{EnvelopeText(envelope)}\n{note.Text}",
            var picture => new List<AIContent> { new TextContent(EnvelopeText(envelope)), picture }
        };
    }

    // The picture, or the line that says why it is not there.
    private static async Task<AIContent> PictureOrNoteAsync(
        ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        // The wire rejects a whole request carrying an image the model cannot take, rather than
        // stripping it — and a later turn may be back on a model that can, so the bytes stay.
        if (withinCap && !context.ModelAcceptsImages)
        {
            return new TextContent(NoVisionPlaceholder(read));
        }

        var limits = context.Limits;
        if (context.ModelAcceptsImages && TooLargeAlone(read, limits))
        {
            return new TextContent(TooLargePlaceholder(
                read, $"{read.SizeBytes} bytes", $"{limits.OnePictureBytes} the model running this turn takes for one picture"));
        }

        if (!withinCap || await context.FetchAsync(StoreKey(read), ct) is not { } picture)
        {
            return new TextContent(Placeholder(read));
        }

        return PictureEdge.Of(picture.Bytes) is { } edge && edge > limits.EdgeAmongMany
            ? new TextContent(TooLargePlaceholder(
                read, $"{edge} pixels on its longer side",
                $"{limits.EdgeAmongMany} the model running this turn takes in a conversation of more than "
                + $"{limits.ManyPictures} pictures"))
            : new DataContent(picture.Bytes, picture.MediaType);
    }

    // A video read is shown as the clip to a model that watches video (ReadClips moves it out of the
    // result on the way to the wire, where a provider will take it), as its stills to one that only sees
    // pictures, and as a line saying so to one that sees neither.
    private static async Task<object?> RewriteVideoAsync(
        object? envelope, ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        var text = EnvelopeText(envelope);
        if (!withinCap)
        {
            return $"{text}\n{VideoPlaceholder(read)}";
        }

        if (context.ModelAcceptsVideo)
        {
            var clip = await context.FetchAsync(StoreKey(read), ct);
            return clip is null
                ? $"{text}\n{VideoPlaceholder(read)}"
                : new List<AIContent> { new TextContent(text), ReadClips.Clip(clip.Bytes, "video/mp4", Label(read), Seconds(read)) };
        }

        if (!context.ModelAcceptsImages)
        {
            var sound = !read.Window!.Heard && (context.ModelAcceptsAudio || context.SoundWrittenDown)
                ? "Read that stretch again with sound set to true to have what is heard in it. "
                : "";
            return $"{text}\n[The video {Label(read)} was not shown: the model running this turn does not accept "
                   + $"video or images. {sound}Don't describe what it contained from memory.]";
        }

        var stills = new List<AIContent>();
        foreach (var (key, index) in StillKeys(read).Select((key, index) => (key, index)))
        {
            if (await context.FetchAsync(key, ct) is not { } still)
            {
                continue;
            }

            // A read kept before the envelope said when its stills are has none to say.
            if (read.Window!.StillSeconds is { } at && index < at.Count)
            {
                stills.Add(new TextContent($"[{at[index].ToString("0.###", CultureInfo.InvariantCulture)} s]"));
            }

            stills.Add(new DataContent(still.Bytes, still.MediaType));
        }

        return stills.Count == 0
            ? $"{text}\n{VideoPlaceholder(read)}"
            : new List<AIContent>
            {
                new TextContent(text),
                new TextContent($"[Still frames of the video {Label(read)}, in order.]")
            }.Concat(stills).Concat(await SoundOrNoteAsync(read, context, ct)).ToList();
    }

    // The sound read with a video's stills, as a recording is, or the line that says why it is not there.
    private static async Task<IReadOnlyList<AIContent>> SoundOrNoteAsync(
        ReadImageReference read, ReadImageContext context, CancellationToken ct)
    {
        if (read.Window is not { SoundBytes: > 0 })
        {
            return [];
        }

        if (!context.ModelAcceptsAudio)
        {
            return [new TextContent(
                "[The sound of that stretch was not played: the model running this turn does not accept audio."
                + (context.SoundWrittenDown ? " Read it again with sound to have what is heard in it written down.]" : "]"))];
        }

        return await context.FetchAsync(SoundKey(read.CallId), ct) is { } sound
            ? [ReadClips.Clip(sound.Bytes, "audio/mpeg", Label(read), Seconds(read))]
            : [new TextContent("[The sound of that stretch is no longer kept. Read it again with sound if you still need it.]")];
    }

    // A recording is played to a model that hears (ReadClips moves it out of the result on the way to the
    // wire, as a video's clip), and to any other named as not played. What another model hears in it is written
    // down when it is read (file_read), never here: a send asks nobody anything.
    private static async Task<object?> RewriteAudioAsync(
        object? envelope, ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        var text = EnvelopeText(envelope);
        if (!withinCap)
        {
            return $"{text}\n{AudioPlaceholder(read)}";
        }

        if (!context.ModelAcceptsAudio)
        {
            return $"{text}\n[The recording {Label(read)} was not played: the model running this turn does not "
                   + $"accept audio. {(context.SoundWrittenDown ? "Read that stretch again to have what is heard in it written down. " : "")}"
                   + "Don't describe what it contained from memory.]";
        }

        var clip = await context.FetchAsync(StoreKey(read), ct);
        return clip is null
            ? $"{text}\n{AudioPlaceholder(read)}"
            : new List<AIContent> { new TextContent(text), ReadClips.Clip(clip.Bytes, "audio/mpeg", Label(read), Seconds(read)) };
    }

    // A PDF is sent whole to a model that reads documents (ReadClips moves it out of the result on the way
    // to the wire, as a clip), and to any other named as not shown, with where its text can still be had.
    private static async Task<object?> RewriteDocumentAsync(
        object? envelope, ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        var text = EnvelopeText(envelope);
        var label = $"you read from {read.Name} ({read.Pages} {(read.Pages == 1 ? "page" : "pages")})";

        // Too long for this model's window (or its vendor's page budget) whatever else is in view: sent,
        // it would push its own round out and the model would read it again. Its bytes stay for a model with
        // room for it.
        if (context.ModelAcceptsDocuments && TooLargeAlone(read, context.Limits))
        {
            return $"{text}\n[The document {label} is too long to send whole in this turn's request: it has room "
                   + $"for at most {context.Limits.ReadDocumentPages} pages. Reading it again will not show it; pull out the "
                   + "text you need in the sandbox with a command (a Python PDF library installs with pip), or tell "
                   + "the person it is too long to read whole here.]";
        }

        if (!withinCap)
        {
            return $"{text}\n{DocumentPlaceholder(label)}";
        }

        if (!context.ModelAcceptsDocuments)
        {
            return $"{text}\n[The document {label} was not shown: the model running this turn does not read "
                   + "documents. Its text can be pulled out in the sandbox with a command; don't describe what it "
                   + "contained from memory.]";
        }

        var document = await context.FetchAsync(StoreKey(read), ct);
        return document is null
            ? $"{text}\n{DocumentPlaceholder(label)}"
            : new List<AIContent>
            {
                new TextContent(text),
                ReadClips.Document(document.Bytes, FileName(read.Name), label, read.Pages)
            };
    }

    private static string FileName(string path) =>
        Path.GetFileName(path.TrimEnd('/')) is { Length: > 0 } name ? name : "document.pdf";

    private static string DocumentPlaceholder(string label) =>
        $"[The document {label} is no longer in view. Read it again if you still need it — the file is still "
        + "there. Don't describe what it contained from memory.]";

    private static string Label(ReadImageReference read) =>
        $"you read from {read.Name} (seconds {ReadClips.Number(read.Window!.From)} to {ReadClips.Number(read.Window.To)})";

    private static double Seconds(ReadImageReference read) => Math.Max(0, read.Window!.To - read.Window.From);

    private static string VideoPlaceholder(ReadImageReference read) =>
        $"[The video {Label(read)} is no longer in view. Read that stretch again if you still need to watch "
        + "it — the file is still there. Don't describe what it contained from memory.]";

    private static string AudioPlaceholder(ReadImageReference read) =>
        $"[The recording {Label(read)} is no longer in view. Read that stretch again if you still need to hear "
        + "it — the file is still there. Don't describe what it contained from memory.]";

    // The same flattened-text rule recognition used, so the model reads the envelope the bridge
    // wrote rather than that text re-serialized as a JSON string.
    private static string EnvelopeText(object? envelope) =>
        FlattenedText(envelope) ?? JsonSerializer.Serialize(envelope);

    // Honest in a way a lost attachment's placeholder cannot be: what the image was read from
    // outlives the image, so asking again really does bring it back. One answer for every way the
    // bytes can be missing — past the picture cap, expired, evicted, or a host with no store at all.
    //
    // Where to ask again differs by origin, and that is the whole difference: a mount still holds
    // the file, while a page's refs died with the session that issued them.
    private static string Placeholder(ReadImageReference read) => read.Origin switch
    {
        ReadImageOrigin.Mount =>
            $"[The image you read from {read.Name} is no longer in view. Read the file again if "
            + "you still need to look at it — it is still on the mount. Don't describe what it "
            + "contained from memory.]",
        ReadImageOrigin.Screenshot =>
            $"[The {read.Name} is no longer in view. Take another with web_screenshot if you still "
            + "need to look — it will show the page as it is then, not as it was. Don't describe "
            + "what it contained from memory.]",
        _ =>
            $"[The image \"{read.Name}\" is no longer in view. Browse the page again and ask for "
            + "it by its new ref if you still need to look at it. Don't describe what it "
            + "contained from memory.]"
    };

    private static string NoVisionPlaceholder(ReadImageReference read) =>
        $"[The image {Describe(read)} was not shown: the model running this turn does not accept "
        + "images. Don't describe what it contained from memory.]";

    private static string TooLargePlaceholder(ReadImageReference read, string size, string most) =>
        $"[The image {Describe(read)} was not shown: at {size} it is over the {most}. Asking for it again will not show it"
        + (read.Origin == ReadImageOrigin.Mount ? "; make a smaller copy with a command and read that. " : ". ")
        + "Don't describe what it contained from memory.]";

    private static string Describe(ReadImageReference read) =>
        read.Origin == ReadImageOrigin.Mount ? $"you read from {read.Name}" : $"\"{read.Name}\"";
}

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
// what a copy of it shown to a person is kept as.
internal sealed record ReadImageReference(
    string CallId, string Name, ReadImageOrigin Origin, int Index = 0, long SizeBytes = 0, string? MediaType = null,
    ReadMediaWindow? Window = null, int Pages = 0);