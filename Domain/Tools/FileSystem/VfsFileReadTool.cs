using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class VfsFileReadTool(IVirtualFileSystemRegistry registry, ReadImageSupport? images = null)
{
    public const string Key = "read";
    public const string Name = "file_read";

    // The argument's wire name, as the framework derives it from RunAsync's parameter: a call the
    // host fabricates for a preload spells it from here so the two cannot drift apart.
    public const string FilePathParameter = "filePath";

    public const string ToolDescription = """
        Reads a file — text, an image, a video, an audio recording or a PDF.
        A text file returns its content with line numbers, formatted as "1: first line\n2: second line\n..." with trailing metadata. Large files are truncated — use offset and limit for pagination.
        An image (png, jpg, jpeg, gif, webp) returns its path, media type and size, and the picture itself arrives inside the tool result, straight after this envelope. offset and limit do not apply to an image and are ignored.
        A video (mp4, m4v, mov, webm, mkv; file_info says its length, its picture's size and whether it has sound before you read it) returns its full length and the stretch shown, and that stretch arrives after the tool results — as a small clip with its sound, or as still frames, each after the second it shows, to a model that only sees pictures. Here offset is the second to start at (default 0) and limit how many seconds to show; one read shows at most about a minute, so read on from where the last stretch ended to see more. Shown frames, choose how many a second and how large: look a long video over at a slow rate first (one read then covers as long as 60 frames do), then look closer at the moments that matter. Frames come without sound: set sound where what is heard matters too, and the stretch's sound is played to you after the tool results, or given written down. A model that sees no pictures gets only that sound, up to about ten minutes a read, and only by setting sound.
        An audio file (mp3, m4a, aac, wav, ogg, oga, opus, flac) works the same way, its stretch arriving after the tool results as a small recording; one read plays at most about ten minutes. Where sound cannot be played to you, the result instead has what another model heard in it, written down line by line and in few words: ask it in listenFor for what those would leave out. A video file holding only sound (a voice recorded as webm) is played as a recording.
        A PDF returns its path, size and page count, and the document itself arrives after the tool results, whole; offset and limit do not apply. A PDF too long or too large to read whole is refused, saying so.
        """;

    private const string IgnoredWindowNote =
        "offset and limit do not apply to an image and were ignored.";

    private const string NoCapabilityNote =
        "The model running this turn does not accept images, so this one was not shown. "
        + "Say so rather than describing what the file might contain.";

    private const string NoStoreNote =
        "This host cannot show images read from a file, so this one was not shown. "
        + "Say so rather than describing what the file might contain.";

    // A fourth reason, and it gets its own words: wearing the host-limitation note told the model
    // something false about the deployment. It means the tool ran outside a tool call — a harness or
    // a direct invocation — so there is no call id to key the bytes under.
    private const string NoCallIdNote =
        "This read did not run as a tool call, so there was nowhere to key what the file holds and it was not "
        + "shown. Say so rather than describing what the file might contain.";

    // A fifth reason: the bytes are keyed by the conversation id the turn's own context carries,
    // because that is the id the send looks them up under. A run with no context (a harness, a
    // benchmark) would store bytes no send can ever fetch — and the model, told the image was
    // shown, would wait for a picture that cannot arrive.
    private const string NoConversationNote =
        "This run carries no conversation context, so there was nowhere to key what the file holds and it "
        + "was not shown. Say so rather than describing what the file might contain.";

    private const string EmptyFileNote =
        "The file is empty — zero bytes — so there is no image to show. "
        + "Say so rather than describing what it might contain.";

    // Still being written, cut short, or a HEIC named .jpg. Kept and sent, it fails every turn from then on (PictureFile).
    private const string NotWholeNote =
        "What the file holds is not a whole PNG, JPEG, GIF or WebP picture, so it was not shown: it may still be being "
        + "written, or have been cut short, or be another kind of file than its name says. See to that before you read it "
        + "again, and don't describe what it might contain.";

    [Description(ToolDescription)]
    public async Task<JsonNode> RunAsync(
        [Description("Virtual path to file (e.g., /library/notes/todo.md)")]
        string filePath,
        [Description("Start from this line number (1-based, default: 1); for a video or audio, the second to start at. Ignored for an image or a PDF.")]
        int? offset = null,
        [Description("Max lines to return; for a video or audio, how many seconds to show. Ignored for an image or a PDF.")]
        int? limit = null,
        [Description("For a video shown as frames: how many a second, evenly spaced (e.g. 0.1 to look a long video over, 10 for fast movement). Left out, a few sharp ones are chosen.")]
        double? framesPerSecond = null,
        [Description("For a video shown as frames: the longer side of each in pixels. Left out, 1024; less costs less, more reads small text.")]
        int? frameSize = null,
        [Description("For a video that does not come to you with its sound (shown as frames, as a clip you cannot hear, or not at all because you see no pictures): true to have what is heard in the stretch. It is not given unasked.")]
        bool sound = false,
        [Description("What you want to know about the sound, answered by the model that writes it down where it is not played to you (e.g. \"how do the takes at 0 s and 5 s differ in onset and pitch?\"). Ask what is heard or how sounds differ, not for a mark: it finds most good. It hears one file at a time, so join those to compare into one first. Its seconds count from offset. Asks for a video's sound too.")]
        string? listenFor = null,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Resolve(filePath, arguments).TryGetValue(out var resolution, out var unresolved))
        {
            return unresolved.ToNode();
        }

        var support = (images ?? ReadImageSupport.None) with
        {
            ListenFor = string.IsNullOrWhiteSpace(listenFor) ? null : listenFor.Trim()
        };
        sound |= support.ListenFor is not null;

        if (ImageFileKinds.MediaTypeFor(filePath) is { } mediaType)
        {
            return await ReadImageAsync(
                resolution, filePath, mediaType,
                windowIgnored: offset is not null || limit is not null,
                cancellationToken);
        }

        if (VideoFileKinds.MediaTypeFor(filePath) is { } videoType)
        {
            // A model that sees nothing may still have what is heard, where it asks: the video is then read as
            // the recording it holds.
            if (sound && support.Inputs() is { Video: false, Images: false } && support.GivesSound())
            {
                return await ReadMediaAsync(
                    resolution, filePath, AsSound(videoType), MediaKind.Audio(support) with { Lead = SoundAloneNote, AskedAgainWith = " and sound set to true" },
                    Asked(offset, limit), support, cancellationToken);
            }

            return await ReadMediaAsync(
                resolution, filePath, videoType, MediaKind.Video(support),
                Asked(offset, limit) with
                {
                    FramesPerSecond = framesPerSecond is > 0 ? framesPerSecond : null,
                    FrameSize = frameSize is > 0 ? frameSize : null,
                    Sound = sound
                },
                support, cancellationToken);
        }

        if (AudioFileKinds.MediaTypeFor(filePath) is { } audioType)
        {
            return await ReadMediaAsync(
                resolution, filePath, audioType, MediaKind.Audio(support), Asked(offset, limit), support, cancellationToken);
        }

        if (DocumentFileKinds.MediaTypeFor(filePath) is { } documentType)
        {
            return await ReadDocumentAsync(
                resolution, filePath, documentType,
                windowIgnored: offset is not null || limit is not null,
                cancellationToken);
        }

        var result = await resolution.Backend.ReadAsync(resolution.RelativePath, offset, limit, cancellationToken);
        // The backend reports the file path in its own coordinates — a disk root even reports the
        // container-absolute one, which the registry would refuse if reused. Echoing the virtual path
        // the caller passed keeps the result reusable as input to every other filesystem tool.
        return result.Map(read => read with { FilePath = filePath }).ToNode();
    }

    private async Task<JsonNode> ReadImageAsync(
        FileSystemResolution resolution, string filePath, string mediaType, bool windowIgnored, CancellationToken ct)
    {
        // Resolved once, so "this host cannot show images" has a single representation rather than
        // being expressible both as a missing record and as a record with a missing store.
        var support = images ?? ReadImageSupport.None;
        var ceiling = support.MaxBytes();

        JsonNode envelope(long? sizeBytes, string? refusal) => FsResultContract.ToNode(
            new FsImageReadResult
            {
                FilePath = filePath,
                MediaType = mediaType,
                SizeBytes = sizeBytes,
                Shown = refusal is null,
                Note = Note(refusal, windowIgnored)
            });

        // A refusal must never cost the transfer: a 15 MB ceiling exists so one turn cannot become
        // enormous, and pulling a file off somebody's laptop in full just to name its size in the
        // refusal is the same cost wearing a different envelope. So the mount is statted first, and
        // everything decidable without the bytes is decided before the first one crosses the wire.
        var stated = await MountBytes.StatSizeAsync(resolution, ct);

        if (stated == 0)
        {
            // A zero-byte file has no picture in it, and a provider rejects an empty image block.
            return envelope(0, EmptyFileNote);
        }

        var callId = support.CurrentCallId();
        var conversationId = support.CurrentConversationId();
        var refusal = (support.Inputs().Images, support.Store, callId, conversationId) switch
        {
            (false, _, _, _) => NoCapabilityNote,
            (_, null, _, _) => NoStoreNote,
            (_, _, null, _) => NoCallIdNote,
            (_, _, _, null) => NoConversationNote,
            _ => null
        };
        if (refusal is not null)
        {
            return envelope(stated, refusal);
        }

        if (stated > ceiling)
        {
            return envelope(stated, OverCeilingNote(stated.Value, exact: true, ceiling));
        }

        var read = await MountBytes.ReadCappedAsync(resolution, ceiling, "an image", ct);
        if (!read.TryGetValue(out var capped, out var unreadable))
        {
            return unreadable.ToNode();
        }

        if (capped.TotalBytes == 0)
        {
            return envelope(0, EmptyFileNote);
        }

        if (capped.Bytes is null)
        {
            // Only a mount that could not stat lands here — or one whose file grew between the
            // stat and the read — so the count is a floor, and the note says so.
            return envelope(capped.TotalBytes, OverCeilingNote(capped.TotalBytes, exact: false, ceiling));
        }

        if (PictureFile.Of(capped.Bytes) is null)
        {
            return envelope(capped.TotalBytes, NotWholeNote);
        }

        await support.Store!.PutAsync(
            conversationId!,
            ReadImageKey.File(callId!),
            new ReadImage
            {
                VirtualPath = filePath, MediaType = mediaType, Bytes = capped.Bytes
            },
            ct);

        return envelope(capped.TotalBytes, refusal: null);
    }

    // A video is pulled whole into the reader, which makes the stretch asked for small; the clip and
    // its stills go to the store under the call, the stills after it by index, and the send picks
    // which the turn's model is shown. Every byte-free refusal comes before the first byte, as an
    // image's does: a two-gigabyte film is not pulled off somebody's laptop to be told no.
    // What differs between a video read and an audio read; the rest — the refusals before any byte, the
    // capped pull, the store, the window — is one path.
    private sealed record MediaKind(
        string Noun,
        string Verb,
        string VerbWithObject,
        string Shows,
        IMediaReader? Reader,
        bool Accepted,
        string NoCapability,
        string NoReader,
        string ClipMediaType,
        Func<bool> StillsOnly,
        Func<ISoundListener?> WrittenDownBy,
        Func<MediaEnvelope, object> Envelope)
    {
        // Said before anything else of a read that was answered.
        public string? Lead { get; init; }

        // What a read on must ask for beside the offset, or it is another read.
        public string AskedAgainWith { get; init; } = "";

        public static MediaKind Video(ReadImageSupport support) => new(
            "video", "watch", "watch", "shows", support.Videos, support.Inputs() is { Video: true } or { Images: true },
            "The model running this turn does not accept video or images, so this video was not shown."
            + (support.GivesSound() ? " Read it again with sound set to true to have what is heard in it." : ""),
            "This host cannot show videos read from a file, so this one was not shown.",
            "video/mp4",
            () => !support.Inputs().Video,
            () => null,
            e => new FsVideoReadResult
            {
                FilePath = e.FilePath, MediaType = e.MediaType, SizeBytes = e.SizeBytes,
                DurationSeconds = e.DurationSeconds, FromSeconds = e.FromSeconds, ToSeconds = e.ToSeconds,
                Shown = e.Shown, Note = e.Note, ClipBytes = e.Made?.Clip?.LongLength,
                Stills = e.Made?.Stills.Count, StillBytes = e.Made?.Stills.Sum(still => still.Jpeg.LongLength),
                StillSeconds = e.Made is { Stills: { Count: > 0 } stills } ? [.. stills.Select(still => Math.Round(still.AtSeconds, 3))] : null,
                SoundBytes = e.SoundBytes, Heard = e.Heard
            });

        // A model that is not played it is told what another heard, where one may be asked.
        public static MediaKind Audio(ReadImageSupport support) => new(
            "audio file", "listen", "listen to", "covers", support.Audio, support.GivesSound(),
            "The model running this turn does not accept audio, so this recording was not played to it.",
            "This host cannot play audio read from a file, so this recording was not played to the model.",
            "audio/mpeg",
            () => false,
            () => support.Inputs().Audio ? null : support.Listener(),
            e => new FsAudioReadResult
            {
                FilePath = e.FilePath, MediaType = e.MediaType, SizeBytes = e.SizeBytes,
                DurationSeconds = e.DurationSeconds, FromSeconds = e.FromSeconds, ToSeconds = e.ToSeconds,
                Shown = e.Shown, Note = e.Note, ClipBytes = e.Made?.Clip?.LongLength, Heard = e.Heard
            });
    }

    private sealed record MediaEnvelope(
        string FilePath,
        string MediaType,
        long? SizeBytes,
        double? DurationSeconds,
        bool Shown,
        string? Note,
        double? FromSeconds = null,
        double? ToSeconds = null,
        MediaReading.Made? Made = null,
        string? Heard = null,
        long? SoundBytes = null);

    private static MediaAsk Asked(int? offset, int? limit) => new(Math.Max(0, offset ?? 0), limit is > 0 ? limit : null);

    private const string SayNotShown = " Say so rather than describing what it might contain.";

    private async Task<JsonNode> ReadMediaAsync(
        FileSystemResolution resolution, string filePath, string mediaType, MediaKind kind, MediaAsk ask, ReadImageSupport support,
        CancellationToken ct)
    {
        JsonNode refused(long? sizeBytes, string note, double? duration = null) => FsResultContract.ToNode(
            kind.Envelope(new MediaEnvelope(filePath, mediaType, sizeBytes, duration, Shown: false, note)));

        var stated = await MountBytes.StatSizeAsync(resolution, ct);
        if (stated == 0)
        {
            return refused(0, $"The file is empty — zero bytes — so there is nothing to {kind.VerbWithObject}.{SayNotShown}");
        }

        var callId = support.CurrentCallId();
        var conversationId = support.CurrentConversationId();
        var refusal = (kind.Accepted, kind.Reader, support.Store, callId, conversationId) switch
        {
            (false, _, _, _, _) => kind.NoCapability + SayNotShown,
            (_, null, _, _, _) or (_, _, null, _, _) => kind.NoReader + SayNotShown,
            (_, _, _, null, _) => NoCallIdNote,
            (_, _, _, _, null) => NoConversationNote,
            _ => null
        };
        if (refusal is not null)
        {
            return refused(stated, refusal);
        }

        var ceiling = kind.Reader!.MaxSourceBytes;
        if (stated > ceiling)
        {
            return refused(stated, OverMediaCeilingNote(kind, stated.Value, exact: true, ceiling));
        }

        // A clip has its sound for a model that hears it. Asked for by any other it is made apart, unless there
        // is no way to give it.
        var soundApart = ask.Sound && support.Inputs() is not { Video: true, Audio: true };
        var given = support.GivesSound();

        // A mount that could not stat is pulled to the ceiling and no further, and the pull then fails
        // rather than ends: a reader handed a cut-off file as whole would spend its time budget on it.
        MediaReading reading;
        try
        {
            reading = await kind.Reader.ReadAsync(
                CappedAsync(resolution.Backend.ReadChunksAsync(resolution.RelativePath, ct), ceiling, ct),
                ask with { StillsOnly = kind.StillsOnly(), Sound = soundApart && given }, ct);
        }
        catch (PastCeilingException past)
        {
            return refused(past.Pulled, OverMediaCeilingNote(kind, past.Pulled, exact: false, ceiling));
        }
        catch (NotSupportedException ex)
        {
            return FsError.Fail<FsVideoReadResult>(
                ToolError.Codes.UnsupportedOperation,
                $"{resolution.RelativePath} cannot be read as a {kind.Noun}: {ex.Message}").ToNode();
        }
        catch (FileSystemOperationException ex)
        {
            return new FsResult<FsVideoReadResult>.Err(ex.Error).ToNode();
        }

        // A video file holding only sound is the recording it is, answered as one: its type said as sound, so
        // the send recognises the envelope as a recording's, and refused to a model that does not hear.
        if (reading is MediaReading.Heard heard)
        {
            return await HeardAsync(filePath, AsSound(mediaType), stated, heard.Recording, support, callId!, conversationId!, ct);
        }

        if (reading is MediaReading.Refused no)
        {
            return refused(stated, no.Reason, no.DurationSeconds);
        }

        var made = (MediaReading.Made)reading;
        var heardApart = soundApart ? await SoundAsync(filePath, made, given, support, callId!, conversationId!, ct) : new VideoSound();
        return await AnswerAsync(filePath, mediaType, stated, kind, made, support, callId!, conversationId!, ct, heardApart);
    }

    private static async Task<JsonNode> HeardAsync(
        string filePath, string mediaType, long? stated, MediaReading.Made recording, ReadImageSupport support,
        string callId, string conversationId, CancellationToken ct)
    {
        var sound = MediaKind.Audio(support);
        return sound.Accepted
            ? await AnswerAsync(filePath, mediaType, stated, sound, recording, support, callId, conversationId, ct)
            : FsResultContract.ToNode(sound.Envelope(new MediaEnvelope(
                filePath, mediaType, stated, recording.DurationSeconds, Shown: false, sound.NoCapability + SayNotShown)));
    }

    // video/webm read as sound is audio/webm: the envelope's audio/ type is what marks a recording's.
    private static string AsSound(string mediaType) =>
        mediaType.StartsWith("video/", StringComparison.Ordinal) ? $"audio/{mediaType["video/".Length..]}" : mediaType;

    private const string WrittenDown =
        "not played to you: another model listened to it and wrote down what it heard, in heard, each line after the "
        + "second it starts at. It can mishear, names above all.";

    // Whoever listens is given the stretch alone, and only a second that starts a line is made the file's.
    private static string WrittenDownNote(ReadImageSupport support, MediaReading.Made made) =>
        support.ListenFor is null
            ? WrittenDown
            : $"{WrittenDown} Its answer to listenFor comes after the lines"
              + (made.FromSeconds > 0 ? $"; a time in it that starts no line counts from second {Seconds(made.FromSeconds)} of the file." : ".");

    // A model cannot know before it reads whether it is played the sound: that turns on what pays for the turn too.
    private const string LeftToYouNote =
        "What sound it has is played to you, so listenFor went to nobody: answer it from what you hear.";

    private const string SoundAloneNote =
        "Only the sound of this file was read: the model running this turn does not accept video or images, so its "
        + "picture was not shown. Don't describe what it might show.";

    private const string NotWrittenDownNote =
        "The model running this turn is not played audio, and this recording could not be written down for it just now.";

    private static async Task<JsonNode> AnswerAsync(
        string filePath, string mediaType, long? stated, MediaKind kind, MediaReading.Made made, ReadImageSupport support,
        string callId, string conversationId, CancellationToken ct, VideoSound? sound = null)
    {
        if (made.Clip is { } recording && kind.WrittenDownBy() is { } listener)
        {
            var heard = await listener.WriteDownAsync(recording, made.FromSeconds, support.ListenFor, ct);
            return FsResultContract.ToNode(kind.Envelope(new MediaEnvelope(
                filePath, mediaType, stated, made.DurationSeconds, Shown: false,
                heard is null ? NotWrittenDownNote + SayNotShown : Joined(kind.Lead, $"This recording was {WrittenDownNote(support, made)}", ReadOnNote(kind, made)),
                made.FromSeconds, made.ToSeconds, Heard: heard)));
        }

        // A read for stills alone has no clip: a model switched to one that watches video later is told the
        // stretch is out of view and reads it again.
        if (made.Clip is { } clip)
        {
            await support.Store!.PutAsync(conversationId, ReadImageKey.File(callId),
                new ReadImage { VirtualPath = filePath, MediaType = kind.ClipMediaType, Bytes = clip }, ct);
        }

        foreach (var (still, index) in made.Stills.Select((still, index) => (still, index)))
        {
            await support.Store!.PutAsync(conversationId, ReadImageKey.Numbered(callId, index),
                new ReadImage { VirtualPath = filePath, MediaType = "image/jpeg", Bytes = still.Jpeg }, ct);
        }

        var played = support.Inputs().Audio && (made.Clip is not null || sound?.PlayedBytes is not null);
        return FsResultContract.ToNode(kind.Envelope(new MediaEnvelope(
            filePath, mediaType, stated, made.DurationSeconds, Shown: true,
            Joined(kind.Lead, sound?.Note, played && support.ListenFor is not null ? LeftToYouNote : null, ReadOnNote(kind, made)),
            made.FromSeconds, made.ToSeconds, made, sound?.Heard, sound?.PlayedBytes)));
    }

    // A video's sound given apart from its picture: played beside it, or what another model heard in it.
    private sealed record VideoSound(long? PlayedBytes = null, string? Heard = null, string? Note = null);

    private static async Task<VideoSound> SoundAsync(
        string filePath, MediaReading.Made made, bool given, ReadImageSupport support, string callId, string conversationId,
        CancellationToken ct)
    {
        if (made.Sound is not { } mp3)
        {
            return new VideoSound(Note: given
                ? "There is no sound in this stretch of the video."
                : "The model running this turn does not accept audio, so the sound was not given: say so if it matters.");
        }

        if (support.Inputs().Audio)
        {
            await support.Store!.PutAsync(conversationId, ReadImageKey.Sound(callId),
                new ReadImage { VirtualPath = filePath, MediaType = "audio/mpeg", Bytes = mp3 }, ct);
            return new VideoSound(PlayedBytes: mp3.LongLength);
        }

        return support.Listener() is { } listener && await listener.WriteDownAsync(mp3, made.FromSeconds, support.ListenFor, ct) is { } heard
            ? new VideoSound(Heard: heard, Note: $"Its sound was {WrittenDownNote(support, made)}")
            : new VideoSound(Note: "Its sound could not be written down for you just now: say so if it matters, rather than guessing at it.");
    }

    private static string? ReadOnNote(MediaKind kind, MediaReading.Made made) =>
        made.ToSeconds < made.DurationSeconds - 0.5
            ? $"This {kind.Shows} seconds {Seconds(made.FromSeconds)} to "
              + $"{Seconds(made.ToSeconds)} of {Seconds(made.DurationSeconds)}. Read again with offset "
              + $"{Seconds(Math.Floor(made.ToSeconds))}{kind.AskedAgainWith} to {kind.Verb} on."
            : null;

    private static string? Joined(params string?[] notes) =>
        string.Join(' ', notes.OfType<string>()) is { Length: > 0 } joined ? joined : null;

    // A PDF is sent whole, as it is, so it is pulled whole — to the reader's ceiling and no further — and
    // checked before it is stored: that it is a PDF at all (a misnamed file would fail every request it
    // stays in view for), and how many pages it has. Every byte-free refusal comes first, as for an image.
    private async Task<JsonNode> ReadDocumentAsync(
        FileSystemResolution resolution, string filePath, string mediaType, bool windowIgnored, CancellationToken ct)
    {
        var support = images ?? ReadImageSupport.None;
        JsonNode envelope(long? sizeBytes, string? refusal, int? pages = null) => FsResultContract.ToNode(
            new FsDocumentReadResult
            {
                FilePath = filePath,
                MediaType = mediaType,
                SizeBytes = sizeBytes,
                Pages = pages,
                Shown = refusal is null,
                Note = (refusal, windowIgnored) switch
                {
                    (null, false) => null,
                    (null, true) => IgnoredDocumentWindowNote,
                    (_, false) => refusal,
                    _ => $"{refusal} {IgnoredDocumentWindowNote}"
                }
            });

        var stated = await MountBytes.StatSizeAsync(resolution, ct);
        if (stated == 0)
        {
            return envelope(0, $"The file is empty — zero bytes — so there is nothing to read.{SayNotShown}");
        }

        var callId = support.CurrentCallId();
        var conversationId = support.CurrentConversationId();
        var refusal = (support.Inputs().Documents, support.Documents, support.Store, callId, conversationId) switch
        {
            (false, _, _, _, _) =>
                "The model running this turn does not read documents, so this PDF was not shown to it. If its "
                + "text is needed, pull it out in the sandbox with a command (a Python PDF library installs with "
                + "pip); otherwise say it could not be read rather than guessing what it holds.",
            (_, null, _, _, _) or (_, _, null, _, _) =>
                $"This host cannot show PDFs read from a file, so this one was not shown.{SayNotShown}",
            (_, _, _, null, _) => NoCallIdNote,
            (_, _, _, _, null) => NoConversationNote,
            _ => null
        };
        if (refusal is not null)
        {
            return envelope(stated, refusal);
        }

        var ceiling = support.Documents!.MaxSourceBytes;
        if (stated > ceiling)
        {
            return envelope(stated, OverDocumentCeilingNote(stated.Value, exact: true, ceiling));
        }

        var read = await MountBytes.ReadCappedAsync(resolution, ceiling, "a PDF", ct);
        if (!read.TryGetValue(out var capped, out var unreadable))
        {
            return unreadable.ToNode();
        }

        if (capped.TotalBytes == 0)
        {
            return envelope(0, $"The file is empty — zero bytes — so there is nothing to read.{SayNotShown}");
        }

        if (capped.Bytes is null)
        {
            return envelope(capped.TotalBytes, OverDocumentCeilingNote(capped.TotalBytes, exact: false, ceiling));
        }

        if (!DocumentFileKinds.LooksLikePdf(capped.Bytes))
        {
            return envelope(capped.TotalBytes, $"The file is named as a PDF but is not a PDF, so it was not shown.{SayNotShown}");
        }

        switch (await support.Documents.ReadAsync(capped.Bytes, ct))
        {
            case DocumentReading.Refused no:
                return envelope(capped.TotalBytes, no.Reason, no.Pages);
            case DocumentReading.Counted counted:
                await support.Store!.PutAsync(conversationId!, ReadImageKey.File(callId!),
                    new ReadImage { VirtualPath = filePath, MediaType = mediaType, Bytes = capped.Bytes }, ct);
                return envelope(capped.TotalBytes, refusal: null, counted.Pages);
            default:
                throw new InvalidOperationException("A document reading is counted or refused.");
        }
    }

    private const string IgnoredDocumentWindowNote = "offset and limit do not apply to a PDF and were ignored.";

    private static string OverDocumentCeilingNote(long size, bool exact, long ceiling) =>
        $"The PDF is {(exact ? "" : "at least ")}{size} bytes, over this host's {ceiling}-byte limit for reading one "
        + "whole. Tell the person it is too large to read; its text can be pulled out in the sandbox with a command.";

    private static string OverMediaCeilingNote(MediaKind kind, long size, bool exact, long ceiling) =>
        $"The {kind.Noun} is {(exact ? "" : "at least ")}{size} bytes, over this host's {ceiling}-byte limit for "
        + $"reading one. Tell the person it is too large to {kind.VerbWithObject}.";

    // Not an IOException, so the reader's gate does not take it for a scratch disk that failed.
    private sealed class PastCeilingException(long pulled) : Exception("The file passed the pull's ceiling.")
    {
        public long Pulled { get; } = pulled;
    }

    // The chunk that passes the ceiling is never handed on; leaving the loop stops a wire backend asking
    // for more.
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> CappedAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, long ceiling,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        long pulled = 0;
        await foreach (var chunk in source.WithCancellation(ct))
        {
            pulled += chunk.Length;
            if (pulled > ceiling)
            {
                throw new PastCeilingException(pulled);
            }

            yield return chunk;
        }
    }

    private static string Seconds(double value) =>
        value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private static string OverCeilingNote(long size, bool exact, long ceiling) =>
        $"The image is {(exact ? "" : "at least ")}{size} bytes, over the {ceiling}-byte limit "
        + "for showing you an image. Resize it below the limit, or tell the person it is too "
        + "large to look at.";

    private static string? Note(string? refusal, bool windowIgnored) =>
        (refusal, windowIgnored) switch
        {
            (null, false) => null,
            (null, true) => IgnoredWindowNote,
            (_, false) => refusal,
            _ => $"{refusal} {IgnoredWindowNote}"
        };
}