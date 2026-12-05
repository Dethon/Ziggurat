using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Extensions;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// Putting an attachment's bytes back where its reference sits, on the way to the model and never
// on the way in. It sits beside TurnDecoration for the same reason: what the model reads that the
// history does not hold belongs in one place, and the copy it produces is thrown away with the
// request (ADR 0020).
//
// Every attachment is sent for the whole conversation (user, 2026-11-27): swapping one for a
// placeholder rewrites the prompt where it sits and bills everything after it again uncached, while
// a picture left in the cached prefix costs a tenth of its tokens. The one bound is the providers'
// own caps on a request: past the newest maxPictures, or past maxPictureBytes of them (a request is
// uploaded whole on every tool round, and Anthropic refuses one over 32 MB), counted from the end,
// a message's pictures become placeholders naming each file — as does any reference whose bytes are gone — so
// the model says the file is gone rather than inventing what it contained. Only newer pictures are
// ever added, so a message past the cap stays past it and costs one cache miss, once. A person's PDF
// is never sent as it was: the model reads its sandbox copy with file_read (user's decision, 2026-12-05).
//
// Only what the turn's model takes goes as bytes (ModelInputs.Takes); anything else — an archive, a
// picture for a model that sees none, a video no channel made a clip of — is named in a line, and its
// sandbox copy is what the model acts on.
//
// It widened rather than splitting when the model learned to read images: an image the model asked
// for is a reference whose bytes have to be put back too, so it counts toward the same cap and
// takes the same shape of placeholder. Where the bytes go differs, and that is ReadImageHydration's half.
public static class AttachmentHydration
{
    public const int DefaultMaxPictures = 100;
    public const long DefaultMaxPictureBytes = 20L * 1024 * 1024;

    // Clips of videos the model read, within the pictures' bytes: a long video read a stretch at a time
    // stacks one per round, and no provider's ceiling for that many has been measured.
    public const long DefaultMaxReadClipBytes = 8L * 1024 * 1024;

    // Pages of PDFs the model read: each is sent whole, and no provider says how many pages a model
    // takes — Anthropic's strictest is 100 in a request, so no request carries more.
    public const int DefaultMaxReadDocumentPages = 100;

    // turn: the turn this send is for, whose identity every fetch is signed as, the earlier messages'
    // files included: a follow-up's photos are fetched for the person asking now, never as whoever
    // sent them, and a channel keeping a household's files hands them to that household's turns alone.
    public static async Task<IReadOnlyList<ChatMessage>> ApplyAsync(
        IReadOnlyList<ChatMessage> messages,
        IAttachmentSource? source,
        ConversationContext? turn,
        ReadImageContext readImages,
        int maxPictures,
        long maxPictureBytes,
        CancellationToken ct,
        ModelInputs? inputs = null,
        long maxReadClipBytes = DefaultMaxReadClipBytes,
        int maxReadDocumentPages = DefaultMaxReadDocumentPages)
    {
        // Parsed once for the whole send. Recognising an image read means serializing every tool
        // result in a message, so asking twice would make every send pay it again for every tool
        // call in the history — reads, searches and everything else included.
        var imageReads = messages.Select(ReadImageHydration.Reads).ToList();

        var hydratesAttachments = source is not null && messages.Any(NeedsHydrating);
        var expandsImages = imageReads.Any(reads => reads.Count > 0);

        if (!hydratesAttachments && !expandsImages)
        {
            return messages;
        }

        // The deployment's page budget, or the model's window where that is smaller: what is past it is
        // past it whichever said so.
        var pages = Math.Min(maxReadDocumentPages, readImages.MaxDocumentPages);
        readImages = readImages with { MaxDocumentPages = pages };
        var takes = inputs ?? ModelInputs.Everything("The model");
        var pastCap = PastCap(
            messages, imageReads, takes, maxPictures, maxPictureBytes, maxReadClipBytes, pages);

        // The turn's own message is the one a model that cannot see its clip is refused over; an
        // earlier one, kept in every request for good, only names what this model is not shown.
        var own = messages.ToList().FindLastIndex(m => m.Role == ChatRole.User);

        var hydrated = new List<ChatMessage>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];

            // The two rewrites touch different kinds of message — attachments sit on a person's
            // turn, read images on a tool message — so each message takes at most one of them.
            hydrated.Add(message switch
            {
                _ when source is not null && NeedsHydrating(message) =>
                    await HydrateAsync(message, source, turn, takes, !pastCap.Contains((index, null)), index == own, ct),
                _ when imageReads[index].Count > 0 =>
                    await ReadImageHydration.ExpandAsync(
                        message, imageReads[index], readImages, callId => !pastCap.Contains((index, callId)), ct),
                _ => message
            });
        }

        return hydrated;
    }

    // What falls past the caps, counting from the newest back: a person's message whole, so a turn's
    // photos are shown or named together, and each call's answer on its own — a round's reads are
    // separate answers, and judged together two that fit only apart would both leave view before the
    // model saw either. What weighs nothing always fits. Only newer files are ever added, so what is
    // past the cap stays past it.
    private static HashSet<(int Message, string? CallId)> PastCap(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<IReadOnlyList<ReadImageReference>> imageReads,
        ModelInputs inputs,
        int maxPictures,
        long maxPictureBytes,
        long maxReadClipBytes,
        int maxReadDocumentPages)
    {
        var units = messages.SelectMany((message, index) => UnitsOf(message, index, imageReads[index], inputs)).ToList();

        // A running total from the end, in one pass: every send runs this over the whole history.
        var past = new HashSet<(int Message, string? CallId)>();
        var (count, bytes, clipBytes, pages) = (0, 0L, 0L, 0);
        for (var index = units.Count - 1; index >= 0; index--)
        {
            var unit = units[index];

            // A read longer than the whole budget is never sent, only named as too long for this model,
            // so it weighs nothing and pushes no older read out of view.
            if (unit.Pages > maxReadDocumentPages)
            {
                continue;
            }

            count += unit.Count;
            bytes += unit.Bytes;
            clipBytes += unit.ClipBytes;
            pages += unit.Pages;
            if (unit.Count > 0 && (count > maxPictures || bytes > maxPictureBytes || clipBytes > maxReadClipBytes
                                   || pages > maxReadDocumentPages))
            {
                past.Add((unit.Message, unit.CallId));
            }
        }

        return past;
    }

    // What one thing the caps judge whole weighs: a message's attachments (CallId null), or one call's reads.
    private sealed record CapUnit(int Message, string? CallId, int Count, long Bytes, long ClipBytes, int Pages);

    private static IEnumerable<CapUnit> UnitsOf(
        ChatMessage message, int index, IReadOnlyList<ReadImageReference> reads, ModelInputs inputs)
    {
        var attached = ClipSelection.PicturesOf(message.GetAttachments() ?? [], inputs);
        return reads
            .GroupBy(read => read.CallId)
            .Select(call => new CapUnit(index, call.Key,
                call.Sum(read => ReadImageHydration.Weight(read, inputs).Count),
                call.Sum(read => ReadImageHydration.Weight(read, inputs).Bytes),
                call.Sum(read => ReadImageHydration.ClipWeight(read, inputs)),
                call.Sum(read => ReadImageHydration.PageWeight(read, inputs))))
            .Prepend(new CapUnit(index, null, attached.Count, attached.Sum(a => a.SizeBytes), 0, 0));
    }

    private static bool NeedsHydrating(ChatMessage message) =>
        message.GetAttachments() is { Count: > 0 }
        || message.GetSandboxPaths() is { Count: > 0 }
        || message.GetLandingFailures() is { Count: > 0 };

    private static async Task<ChatMessage> HydrateAsync(
        ChatMessage message, IAttachmentSource source, ConversationContext? turn, ModelInputs inputs, bool withinCap,
        bool own, CancellationToken ct)
    {
        // Decided before any byte is fetched, so a still the model will not be sent is never asked
        // for and a refused turn costs the channel nothing.
        var attachments = ClipSelection.For(
            message.GetAttachments() ?? [], inputs, withinCap, refuses: own);

        // An answer held to a schema cannot say a file never reached it — an estimate would be numbers
        // for a meal the model never saw — so that turn is refused rather than sent a name. Another model
        // is suggested only where one would be sent the file.
        if (own && message.GetResponseFormat() is not null
                && attachments.Where(a => !inputs.Takes(a)).ToList() is { Count: > 0 } unseen)
        {
            throw new AttachmentRefusedException(
                $"{inputs.Model} cannot read {string.Join(", ", unseen.Select(a => a.FileName))}, and an " +
                "answer held to a schema cannot say so. " +
                (unseen.All(ModelInputs.Everything(inputs.Model).Takes)
                    ? "Pick a different model and send it again."
                    : "Send it in an ordinary message instead."));
        }
        var channelId = message.GetAttachmentChannelId();
        // Landing ran wherever there is a sandbox, and named every file as landed or failed; a message
        // it said nothing about is one no filesystem the model reaches holds a copy of. Asked file by file:
        // one named as failed has no copy, whatever its neighbours did. Failures are named by file name,
        // so of two files sharing one, a failed one leaves both said to be out of reach — the cautious
        // reading, and the landing notes still name the copy that is there.
        var failures = message.GetLandingFailures() ?? [];
        var landingRan = message.GetSandboxPaths() is { Count: > 0 } || failures.Count > 0;
        bool landed(AttachmentReference attachment) => landingRan && !failures.Contains(attachment.FileName);
        var shown = attachments.Count > 0 && !string.IsNullOrWhiteSpace(channelId)
            ? await ShowAsync(
                attachments, source, channelId!, message.GetAttachmentHouseholdId(), turn, withinCap, inputs,
                landed, ct)
            : [];

        // The files first, then where they landed: a path named ahead of a picture the model could
        // already see read as an errand to fetch it, and jonas file_read a photo it had just
        // described (2026-10-18). Named as shown only when every file went, because the sandbox
        // copy is the only one the model has of a file that did not; where some went, it is told so.
        var contents = new List<AIContent>(shown);
        var sent = shown.Count(c => c is DataContent);
        var shownHere = sent == 0 ? AttachmentLanding.ShownHere.None
            : sent == shown.Count ? AttachmentLanding.ShownHere.All
            : AttachmentLanding.ShownHere.Some;

        // Where the files landed in the sandbox, named so the model can act on them without
        // being told a tool exists. It outlives a picture past the cap, because the file stays in
        // the sandbox after the bytes stop being sent.
        if (message.GetSandboxPaths() is { Count: > 0 } paths)
        {
            contents.Add(new TextContent(AttachmentLanding.Describe(
                paths, shownHere)));
        }

        // Which files never got there, so the model's answers account for them rather than planning
        // commands against paths that do not exist.
        if (message.GetLandingFailures() is { Count: > 0 } failed)
        {
            contents.Add(new TextContent(AttachmentLanding.DescribeFailures(failed)));
        }

        return Append(message, contents);
    }

    private static async Task<IReadOnlyList<AIContent>> ShowAsync(
        IReadOnlyList<AttachmentReference> attachments,
        IAttachmentSource source,
        string channelId,
        string? householdId,
        ConversationContext? turn,
        bool withinCap,
        ModelInputs inputs,
        Func<AttachmentReference, bool> landed,
        CancellationToken ct)
    {
        var contents = new List<AIContent>(attachments.Count);
        foreach (var attachment in attachments)
        {
            // Asked of every message, the turn's own included: no channel refuses a file over the
            // model any more, and the wire rejects a whole request carrying a part its model cannot
            // take. Decided before the fetch, so a file never sent is never asked for.
            if (!inputs.Takes(attachment))
            {
                contents.Add(new TextContent(NotShown(attachment, landed(attachment), inputs)));
                continue;
            }

            var bytes = withinCap
                ? await source.FetchAsync(channelId, householdId, attachment.Id, turn, ct)
                : null;
            contents.Add(bytes is not null
                ? new DataContent(bytes, AttachmentKinds.Canonical(attachment.MediaType))
                : new TextContent(Placeholder(attachment)));
        }

        return contents;
    }

    private static ChatMessage Append(ChatMessage message, IReadOnlyList<AIContent> contents)
    {
        if (contents.Count == 0)
        {
            return message;
        }

        var copy = message.Clone();
        copy.Contents = [.. copy.Contents, .. contents];
        return copy;
    }

    // Where it went is the landing notes' to say, beside this one; with no sandbox there are none, so
    // this line has to say the file is out of reach itself.
    // A video or recording landed in the sandbox can still be watched or heard, a stretch at a time,
    // through file_read (VfsFileReadTool), by a model that takes video or pictures, or audio: said so,
    // rather than "cannot read".
    private static string NotShown(AttachmentReference attachment, bool landed, ModelInputs inputs)
    {
        // A voice a browser recorded comes as audio/webm: a video container by its name, a recording by its
        // type, and file_read plays it as one.
        var sound = attachment.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
        if (landed && !sound && (inputs.Video || inputs.Images) && VideoFileKinds.MediaTypeFor(attachment.FileName) is not null)
        {
            return $"[The video {attachment.FileName} ({attachment.MediaType}) is not shown here as it was sent. " +
                   "To watch it, read its sandbox copy with file_read: up to about a minute at a time, offset and " +
                   "limit in seconds.]";
        }

        if (landed && DocumentFileKinds.MediaTypeFor(attachment.FileName) is not null)
        {
            return inputs.Documents
                ? $"[The document {attachment.FileName} ({attachment.MediaType}) is not shown here as it was sent. " +
                  "To read it, read its sandbox copy with file_read; one too long to read whole can have its text " +
                  "pulled out in the sandbox with a command.]"
                : $"[The document {attachment.FileName} ({attachment.MediaType}) is not shown to you: the model " +
                  "running this turn does not read documents. Its text can be pulled out of its sandbox copy with " +
                  "a command.]";
        }

        // A WebM voice is opened as a video first, so file_read refuses it before any byte to a model that
        // sees nothing: pointed at it only where the read would reach the sound.
        if (landed && inputs.Audio && (AudioFileKinds.MediaTypeFor(attachment.FileName) is not null
                                       || (sound && (inputs.Video || inputs.Images)
                                                 && VideoFileKinds.MediaTypeFor(attachment.FileName) is not null)))
        {
            return $"[The recording {attachment.FileName} ({attachment.MediaType}) is not played here as it was " +
                   "sent. To hear it, read its sandbox copy with file_read: up to about ten minutes at a time, " +
                   "offset and limit in seconds.]";
        }

        return NotShown(attachment, landed);
    }

    private static string NotShown(AttachmentReference attachment, bool landed) =>
        $"[The attachment {attachment.FileName} ({attachment.MediaType}) is not shown to you: the model " +
        "running this turn cannot read this kind of file directly." + (landed
            ? "]"
            : " It is not on any filesystem you can reach either, so say so if the answer needed it, and " +
              "don't describe what it contained from memory.]");

    private static string Placeholder(AttachmentReference attachment) =>
        $"[The attachment {attachment.FileName} ({attachment.MediaType}) is no longer available to you. " +
        "Say so if asked about it rather than describing what it contained.]";
}