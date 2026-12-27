using System.Globalization;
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
    // Read once per message and handed on: asking a result what it shows means parsing it, a cost every
    // send would otherwise pay again for every tool call in the history.
    public static IReadOnlyList<ReadImageReference> Reads(ChatMessage message) =>
        message.Role != ChatRole.Tool
            ? []
            : [.. message.Contents.OfType<FunctionResultContent>().SelectMany(result => ToolResult.Of(result).Shown)];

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
        foreach (var key in read.Keys)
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
                result.CallId, await RewriteAsync(ToolResult.Of(result).Text, group, context, withinCap(result.CallId), ct)));
        }

        var copy = message.Clone();
        copy.Contents = contents;
        return copy;
    }

    private static async Task<object?> RewriteAsync(
        string text,
        IReadOnlyList<ReadImageReference> reads,
        ReadImageContext context,
        bool withinCap,
        CancellationToken ct)
    {
        // The common case by far -- a mount read, or a call that asked for one picture -- keeps the
        // single-envelope shape the wire and the truncator already estimate correctly.
        if (reads.Count == 1)
        {
            return await RewriteOneAsync(text, reads[0], context, withinCap, ct);
        }

        // A loop because every iteration awaits the store, and the order the parts are appended in
        // is the order the model reads them.
        var parts = new List<AIContent> { new TextContent(text) };
        foreach (var read in reads)
        {
            parts.Add(await PictureOrNoteAsync(read, context, withinCap, ct));
        }

        return parts;
    }

    private static async Task<object?> RewriteOneAsync(
        string text,
        ReadImageReference read,
        ReadImageContext context,
        bool withinCap,
        CancellationToken ct)
    {
        if (read.Origin == ReadImageOrigin.Audio)
        {
            return await RewriteAudioAsync(text, read, context, withinCap, ct);
        }

        if (read.Origin == ReadImageOrigin.Document)
        {
            return await RewriteDocumentAsync(text, read, context, withinCap, ct);
        }

        if (read.Origin == ReadImageOrigin.Video)
        {
            return await RewriteVideoAsync(text, read, context, withinCap, ct);
        }

        return await PictureOrNoteAsync(read, context, withinCap, ct) switch
        {
            TextContent note => $"{text}\n{note.Text}",
            var picture => new List<AIContent> { new TextContent(text), picture }
        };
    }

    // The picture, or the line that says why it is not there.
    private static async Task<AIContent> PictureOrNoteAsync(
        ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        // The wire rejects a whole request carrying an image the model cannot take, rather than
        // stripping it — and a later turn may be back on a model that can, so the bytes stay.
        if (withinCap && !context.Inputs.Images)
        {
            return new TextContent(NoVisionPlaceholder(read));
        }

        var limits = context.Limits;
        if (context.Inputs.Images && TooLargeAlone(read, limits))
        {
            return new TextContent(TooLargePlaceholder(
                read, $"{read.SizeBytes} bytes", $"{limits.OnePictureBytes} the model running this turn takes for one picture"));
        }

        if (!withinCap || await context.FetchAsync(read.Key, ct) is not { } picture)
        {
            return new TextContent(Placeholder(read));
        }

        return PictureFile.Of(picture.Bytes) switch
        {
            null => new TextContent(NotWholePlaceholder(read)),
            { Edge: var edge } when edge > limits.EdgeAmongMany => new TextContent(TooLargePlaceholder(
                read, $"{edge} pixels on its longer side",
                $"{limits.EdgeAmongMany} the model running this turn takes in a conversation of more than "
                + $"{limits.ManyPictures} pictures")),
            var whole => new DataContent(picture.Bytes, whole.MediaType)
        };
    }

    // A video read is shown as the clip to a model that watches video (ReadClips moves it out of the
    // result on the way to the wire, where a provider will take it), as its stills to one that only sees
    // pictures, and as a line saying so to one that sees neither.
    private static async Task<object?> RewriteVideoAsync(
        string text, ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        if (!withinCap)
        {
            return $"{text}\n{VideoPlaceholder(read)}";
        }

        if (context.Inputs.Video)
        {
            var clip = await context.FetchAsync(read.Key, ct);
            return clip is null
                ? $"{text}\n{VideoPlaceholder(read)}"
                : new List<AIContent> { new TextContent(text), ReadClips.Clip(clip.Bytes, "video/mp4", Label(read), Seconds(read)) };
        }

        if (!context.Inputs.Images)
        {
            var sound = !read.Window!.Heard && (context.Inputs.Audio || context.Inputs.SoundWrittenDown)
                ? "Read that stretch again with sound set to true to have what is heard in it. "
                : "";
            return $"{text}\n[The video {Label(read)} was not shown: the model running this turn does not accept "
                   + $"video or images. {sound}Don't describe what it contained from memory.]";
        }

        var stills = new List<AIContent>();
        foreach (var (key, index) in read.StillKeys.Select((key, index) => (key, index)))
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

        if (!context.Inputs.Audio)
        {
            return [new TextContent(
                "[The sound of that stretch was not played: the model running this turn does not accept audio."
                + (context.Inputs.SoundWrittenDown ? " Read it again with sound to have what is heard in it written down.]" : "]"))];
        }

        return await context.FetchAsync(read.SoundKey, ct) is { } sound
            ? [ReadClips.Clip(sound.Bytes, "audio/mpeg", Label(read), Seconds(read))]
            : [new TextContent("[The sound of that stretch is no longer kept. Read it again with sound if you still need it.]")];
    }

    // A recording is played to a model that hears (ReadClips moves it out of the result on the way to the
    // wire, as a video's clip), and to any other named as not played. What another model hears in it is written
    // down when it is read (file_read), never here: a send asks nobody anything.
    private static async Task<object?> RewriteAudioAsync(
        string text, ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        if (!withinCap)
        {
            return $"{text}\n{AudioPlaceholder(read)}";
        }

        if (!context.Inputs.Audio)
        {
            return $"{text}\n[The recording {Label(read)} was not played: the model running this turn does not "
                   + $"accept audio. {(context.Inputs.SoundWrittenDown ? "Read that stretch again to have what is heard in it written down. " : "")}"
                   + "Don't describe what it contained from memory.]";
        }

        var clip = await context.FetchAsync(read.Key, ct);
        return clip is null
            ? $"{text}\n{AudioPlaceholder(read)}"
            : new List<AIContent> { new TextContent(text), ReadClips.Clip(clip.Bytes, "audio/mpeg", Label(read), Seconds(read)) };
    }

    // A PDF is sent whole to a model that reads documents (ReadClips moves it out of the result on the way
    // to the wire, as a clip), and to any other named as not shown, with where its text can still be had.
    private static async Task<object?> RewriteDocumentAsync(
        string text, ReadImageReference read, ReadImageContext context, bool withinCap, CancellationToken ct)
    {
        var label = $"you read from {read.Name} ({read.Pages} {(read.Pages == 1 ? "page" : "pages")})";

        // Too long for this model's window (or its vendor's page budget) whatever else is in view: sent,
        // it would push its own round out and the model would read it again. Its bytes stay for a model with
        // room for it.
        if (context.Inputs.Documents && TooLargeAlone(read, context.Limits))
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

        if (!context.Inputs.Documents)
        {
            return $"{text}\n[The document {label} was not shown: the model running this turn does not read "
                   + "documents. Its text can be pulled out in the sandbox with a command; don't describe what it "
                   + "contained from memory.]";
        }

        var document = await context.FetchAsync(read.Key, ct);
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

    // file_read shows none such any more, so one is a page's, or was read before it looked: a file may be whole by now.
    private static string NotWholePlaceholder(ReadImageReference read) =>
        $"[The image {Describe(read)} was not shown: what was kept of it is not a whole picture. "
        + (read.Origin == ReadImageOrigin.Mount ? "Read the file again if you still need to look at it. " : "")
        + "Don't describe what it contained from memory.]";

    private static string TooLargePlaceholder(ReadImageReference read, string size, string most) =>
        $"[The image {Describe(read)} was not shown: at {size} it is over the {most}. Asking for it again will not show it"
        + (read.Origin == ReadImageOrigin.Mount ? "; make a smaller copy with a command and read that. " : ". ")
        + "Don't describe what it contained from memory.]";

    private static string Describe(ReadImageReference read) =>
        read.Origin == ReadImageOrigin.Mount ? $"you read from {read.Name}" : $"\"{read.Name}\"";
}