using System.Text.Json;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

public class ToolImagesTests
{
    private static JsonElement Envelope(object envelope) => JsonSerializer.SerializeToElement(envelope, FsResultContract.SerializerOptions);

    // A file read is one picture, keyed by its call alone, and named by its own file.
    [Fact]
    public void AnImageRead_IsOnePicture_KeptUnderTheConversationsDirectory()
    {
        var result = new FunctionResultContent("call_1", Envelope(new FsImageReadResult
        {
            FilePath = "/vault/photos/cat.png", MediaType = "image/png", SizeBytes = 1234, Shown = true
        }));

        var shown = ToolImages.Of(result, "42:7").ShouldHaveSingleItem();

        shown.StoreKey.ShouldBe("call_1");
        shown.Reference.Id.ShouldBe("42-7/tool-call_1");
        (shown.Reference.FileName, shown.Reference.MediaType, shown.Reference.SizeBytes).ShouldBe(("cat.png", "image/png", 1234));
    }

    // A view_image answer names several pictures after its own envelope, each keyed by its place, as the
    // bridge stored them; a refused one takes its place and shows nothing.
    [Fact]
    public void APagesPictures_AreEachKeyedByTheirPlace()
    {
        var text = string.Join("\n\n",
            """{"images":2}""",
            JsonSerializer.Serialize(new PageImageResult { ImageRef = "i-1", Label = "A red bicycle", MediaType = "image/jpeg", Shown = true }, FsResultContract.SerializerOptions),
            JsonSerializer.Serialize(new PageImageResult { ImageRef = "i-2", Label = "gone", MediaType = "image/jpeg", Shown = false, Note = "refused" }, FsResultContract.SerializerOptions),
            JsonSerializer.Serialize(new PageImageResult { ImageRef = "i-3", Label = "", MediaType = "image/webp", Shown = true }, FsResultContract.SerializerOptions));

        var shown = ToolImages.Of(new FunctionResultContent("c9", text), "42:7");

        shown.Select(s => (s.StoreKey, s.Reference.Id, s.Reference.FileName)).ShouldBe(
        [
            ("c9#1", "42-7/tool-c9-1", "A red bicycle.jpg"),
            ("c9#3", "42-7/tool-c9-3", "image.webp")
        ]);
    }

    // A file shown to the person is theirs, not a picture the model looked at: named apart, kept under a
    // key of its own beside the call's, and by its own file name.
    [Fact]
    public void AFileShownToThePerson_IsNoneOfTheModelsPictures_AndIsNamedByItsCall()
    {
        var result = new FunctionResultContent("call_1", Envelope(new FsShownFileResult
        {
            FilePath = "/sandbox/out/report.xlsx", FileName = "report.xlsx", MediaType = "application/zip", SizeBytes = 99,
            ShownToPerson = true
        }));

        ToolImages.Of(result, "42:7").ShouldBeEmpty();
        var shown = ToolImages.ForThePerson(result, "42:7").ShouldHaveSingleItem();
        shown.StoreKey.ShouldBe("call_1#shown");
        shown.Reference.Id.ShouldBe("42-7/shown-call_1");
        (shown.Reference.FileName, shown.Reference.MediaType, shown.Reference.SizeBytes).ShouldBe(("report.xlsx", "application/zip", 99));
    }

    // The mark rides on the reference, live and out of the history alike, and on no other file's: an installed
    // page from before reads a reference it knows.
    [Fact]
    public void AVisual_IsMarkedOnItsReference_AndNoOtherFileIs()
    {
        AttachmentReference shown(bool visual) => ToolImages.ForThePerson(new FunctionResultContent("c1", Envelope(new FsShownFileResult
        {
            FilePath = "/week.html", FileName = "week.html", MediaType = "text/html", SizeBytes = 9, ShownToPerson = true, Visual = visual
        })), "42:7").ShouldHaveSingleItem().Reference;

        shown(true).Visual.ShouldBeTrue();
        JsonSerializer.Serialize(shown(true)).ShouldContain("\"Visual\":true");
        shown(false).Visual.ShouldBeFalse();
        JsonSerializer.Serialize(shown(false)).ShouldNotContain("Visual");
    }

    [Fact]
    public void AFileThatCouldNotBeShown_OrAnyOtherAnswer_IsNothingForThePerson()
    {
        ToolImages.ForThePerson(new FunctionResultContent("c1", "plain words"), "42:7").ShouldBeEmpty();
        ToolImages.ForThePerson(new FunctionResultContent("c1", Envelope(new FsShownFileResult
        {
            FilePath = "/a.bin", FileName = "a.bin", MediaType = "application/octet-stream", ShownToPerson = false, Note = "too large"
        })), "42:7").ShouldBeEmpty();
        ToolImages.ForThePerson(new FunctionResultContent("c1", Envelope(new FsImageReadResult
        {
            FilePath = "/a.png", MediaType = "image/png", SizeBytes = 1, Shown = true
        })), "42:7").ShouldBeEmpty();
    }

    [Fact]
    public void AnAnswerThatShowedNoPicture_HasNone()
    {
        ToolImages.Of(new FunctionResultContent("c1", "plain words"), "42:7").ShouldBeEmpty();
        ToolImages.Of(new FunctionResultContent("c1", Envelope(new FsImageReadResult
        {
            FilePath = "/a.png", MediaType = "image/png", Shown = false, Note = "too large"
        })), "42:7").ShouldBeEmpty();
    }

    // A video read is shown in the chat as the clip the model watched, never its stills, named as the
    // MP4 it is whatever the file was.
    [Fact]
    public void AVideoRead_IsItsClip_NamedAsAnMp4()
    {
        var result = new FunctionResultContent("call_3", Envelope(new FsVideoReadResult
        {
            FilePath = "/sandbox/uploads/party.mov", MediaType = "video/quicktime", SizeBytes = 90_000_000,
            DurationSeconds = 185, FromSeconds = 60, ToSeconds = 120, Shown = true,
            ClipBytes = 2_000_000, Stills = 8, StillBytes = 800_000
        }));

        var shown = ToolImages.Of(result, "42:7").ShouldHaveSingleItem();

        shown.StoreKey.ShouldBe("call_3");
        shown.Reference.Id.ShouldBe("42-7/tool-call_3");
        (shown.Reference.FileName, shown.Reference.MediaType, shown.Reference.SizeBytes)
            .ShouldBe(("party.mp4", "video/mp4", 2_000_000));
    }

    // Read for a model that sees only pictures, a video has no clip: the chat shows the stills it was shown.
    [Fact]
    public void AVideoReadForStillsAlone_IsItsStills_NamedAsJpegs()
    {
        var result = new FunctionResultContent("call_3", Envelope(new FsVideoReadResult
        {
            FilePath = "/sandbox/uploads/party.mov", MediaType = "video/quicktime", SizeBytes = 90_000_000,
            DurationSeconds = 185, FromSeconds = 60, ToSeconds = 120, Shown = true,
            Stills = 2, StillBytes = 800
        }));

        var shown = ToolImages.Of(result, "42:7");

        shown.Select(s => s.StoreKey).ShouldBe(["call_3#0", "call_3#1"]);
        shown.Select(s => (s.Reference.Id, s.Reference.FileName, s.Reference.MediaType)).ShouldBe(
        [
            ("42-7/tool-call_3-0", "party-1.jpg", "image/jpeg"),
            ("42-7/tool-call_3-1", "party-2.jpg", "image/jpeg")
        ]);
    }

    [Fact]
    public void AVideoReadForStillsWithItsSound_ShowsTheSoundAfterThem()
    {
        var result = new FunctionResultContent("call_3", Envelope(new FsVideoReadResult
        {
            FilePath = "/sandbox/uploads/party.mov", MediaType = "video/quicktime", DurationSeconds = 185, FromSeconds = 60,
            ToSeconds = 120, Shown = true, Stills = 1, StillBytes = 800, SoundBytes = 240_000
        }));

        var sound = ToolImages.Of(result, "42:7")[^1];

        sound.StoreKey.ShouldBe("call_3#sound");
        (sound.Reference.FileName, sound.Reference.MediaType, sound.Reference.SizeBytes).ShouldBe(("party.mp3", "audio/mpeg", 240_000));
    }

    // The model may look at dozens of frames; the chat shows a few spread over the read, from its first on.
    [Fact]
    public void AVideoReadAsManyFrames_ShowsAFewSpreadOverIt()
    {
        var result = new FunctionResultContent("call_3", Envelope(new FsVideoReadResult
        {
            FilePath = "/sandbox/uploads/party.mov", MediaType = "video/quicktime", DurationSeconds = 185, FromSeconds = 0,
            ToSeconds = 60, Shown = true, Stills = 60, StillBytes = 6_000_000
        }));

        var shown = ToolImages.Of(result, "42:7");

        shown.Select(s => s.StoreKey).ShouldBe(
            ["call_3#0", "call_3#7", "call_3#15", "call_3#22", "call_3#30", "call_3#37", "call_3#45", "call_3#52"]);
        shown[1].Reference.FileName.ShouldBe("party-8.jpg");
    }

    // A recording read is shown as the MP3 the model heard; one it was refused shows nothing, though its
    // envelope's fields are all an image read's.
    [Fact]
    public void ARecordingRead_IsItsClip_NamedAsAnMp3_AndARefusedOneIsNothing()
    {
        var heard = new FunctionResultContent("call_4", Envelope(new FsAudioReadResult
        {
            FilePath = "/sandbox/uploads/note.m4a", MediaType = "audio/mp4", SizeBytes = 9_000_000,
            DurationSeconds = 900, FromSeconds = 0, ToSeconds = 600, Shown = true, ClipBytes = 2_400_000
        }));
        var refused = new FunctionResultContent("call_5", Envelope(new FsAudioReadResult
        {
            FilePath = "/sandbox/uploads/note.m4a", MediaType = "audio/mp4", SizeBytes = 9_000_000, Shown = false,
            Note = "The model running this turn does not accept audio."
        }));

        var shown = ToolImages.Of(heard, "42:7").ShouldHaveSingleItem();

        shown.StoreKey.ShouldBe("call_4");
        (shown.Reference.FileName, shown.Reference.MediaType, shown.Reference.SizeBytes)
            .ShouldBe(("note.mp3", "audio/mpeg", 2_400_000));
        ToolImages.Of(refused, "42:7").ShouldBeEmpty();
    }

    // A PDF read is the file itself, sent as it was, so it keeps its own name and type; one refused
    // shows nothing.
    [Fact]
    public void ADocumentRead_IsThePdfItself_NamedByItsFile_AndARefusedOneIsNothing()
    {
        var read = new FunctionResultContent("call_6", Envelope(new FsDocumentReadResult
        {
            FilePath = "/sandbox/uploads/lease.pdf", MediaType = "application/pdf", SizeBytes = 80_000, Pages = 4,
            Shown = true
        }));
        var refused = new FunctionResultContent("call_7", Envelope(new FsDocumentReadResult
        {
            FilePath = "/sandbox/uploads/lease.pdf", MediaType = "application/pdf", SizeBytes = 80_000, Pages = 300,
            Shown = false, Note = "The PDF has 300 pages."
        }));

        var shown = ToolImages.Of(read, "42:7").ShouldHaveSingleItem();

        shown.StoreKey.ShouldBe("call_6");
        (shown.Reference.FileName, shown.Reference.MediaType, shown.Reference.SizeBytes)
            .ShouldBe(("lease.pdf", "application/pdf", 80_000));
        ToolImages.Of(refused, "42:7").ShouldBeEmpty();
    }
}