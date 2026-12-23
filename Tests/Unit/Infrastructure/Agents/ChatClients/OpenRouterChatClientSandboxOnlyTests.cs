using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A file the turn's model cannot take as bytes is never sent as bytes: a zip, a picture to a model
// that sees none, a raw video no channel made a clip of. It reaches the model as a line naming it,
// and the sandbox copy is what it can act on — or, where there is none, the model is told so.
public class OpenRouterChatClientSandboxOnlyTests
{
    private const string LandedArchive = "/sandbox/uploads/7-42/turn/data.zip";

    private readonly Mock<IChatClient> _innerClient = new();
    private readonly CountingAttachmentSource _source = new();

    private static readonly AttachmentReference _archive = new()
    {
        Id = "7-42/zip",
        FileName = "data.zip",
        MediaType = "application/zip",
        SizeBytes = 4
    };

    private static readonly AttachmentReference _photo = new()
    {
        Id = "7-42/png",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    private static readonly AttachmentReference _document = new()
    {
        Id = "7-42/pdf",
        FileName = "scan.pdf",
        MediaType = "application/pdf",
        SizeBytes = 4
    };

    [Fact]
    public async Task AnArchive_IsNeverFetchedOrSent_AndIsNamedBesideItsSandboxCopy()
    {
        var message = Sent(_archive);
        message.SetSandboxPaths([LandedArchive]);

        var captured = await SendAsync([message]);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        _source.Fetched.ShouldBeEmpty();
        var text = Text(captured[0]);
        text.ShouldContain("data.zip");
        text.ShouldContain(AttachmentLanding.Describe([LandedArchive], AttachmentLanding.ShownHere.None));
    }

    // No sandbox lands nothing and says nothing of it, so the line naming the file has to say the
    // file is out of reach itself — otherwise the model is handed a name and nothing else.
    [Fact]
    public async Task AnArchive_WithNoSandbox_IsNamedAsOutOfReach()
    {
        var captured = await SendAsync([Sent(_archive)]);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        var text = Text(captured[0]);
        text.ShouldContain("data.zip");
        text.ShouldContain("not on any filesystem you can reach");
    }

    // Channels no longer refuse a picture over the model; the send is what keeps it off a wire that
    // would reject the whole request.
    [Fact]
    public async Task APhotoOnTheTurnsOwnMessage_ToAModelThatTakesNoImages_IsNamedNotSent()
    {
        var captured = await SendAsync([Sent(_photo)], acceptsImages: false);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        _source.Fetched.ShouldBeEmpty();
        Text(captured[0]).ShouldContain("photo.png");
    }

    // A PDF a person sent is read from its sandbox copy when the model needs it, as a video or a
    // recording is (user's decision, 2026-12-05): sent as it was, it stayed in every request after.
    [Fact]
    public async Task ALandedPdf_IsNeverSent_AndIsNamedWithHowToReadIt()
    {
        var message = Sent(_document);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/scan.pdf"]);

        var captured = await SendAsync([message]);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        _source.Fetched.ShouldBeEmpty();
        var text = Text(captured[0]);
        text.ShouldContain("scan.pdf");
        text.ShouldContain("file_read");
        text.ShouldNotContain("cannot read this kind of file");
    }

    [Fact]
    public async Task ALandedPdf_ToAModelThatDoesNotReadDocuments_IsNamedWithTheSandboxToPullItsTextOut()
    {
        var message = Sent(_document);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/scan.pdf"]);

        var text = Text((await SendAsync([message], acceptsDocuments: false))[0]);

        text.ShouldContain("does not read documents");
        text.ShouldContain("sandbox");
        text.ShouldNotContain("file_read");
    }

    [Fact]
    public async Task APdf_WithNoSandbox_IsNamedAsOutOfReach()
    {
        var captured = await SendAsync([Sent(_document)]);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        Text(captured[0]).ShouldContain("not on any filesystem you can reach");
    }

    // A picture format no provider reads (an SVG, a HEIC) rejects the whole request, and the message
    // would stay in every later one.
    [Theory]
    [InlineData("drawing.svg", "image/svg+xml")]
    [InlineData("phone.heic", "image/heic")]
    public async Task APictureFormatNoProviderReads_IsNamedNotSent(string fileName, string mediaType)
    {
        var captured = await SendAsync([Sent(_photo with { FileName = fileName, MediaType = mediaType })]);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        Text(captured[0]).ShouldContain(fileName);
    }

    // A clip is a video a channel normalised and named stills for (ADR 0045). A video a person sent
    // as it was is neither, and goes to the sandbox alone rather than as an unbounded video part.
    [Fact]
    public async Task AVideoNoChannelMadeAClipOf_IsNamedNotSent_EvenToAModelThatTakesVideo()
    {
        var video = _photo with { Id = "7-42/mov", FileName = "holiday.mp4", MediaType = "video/mp4" };

        var captured = await SendAsync([Sent(video)]);

        captured[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        Text(captured[0]).ShouldContain("holiday.mp4");
    }

    // A video the person sent is not sent as it was, but its sandbox copy can be watched a stretch at a
    // time: the line naming it says how, or the model takes "cannot read this kind of file" at its word.
    [Fact]
    public async Task ALandedVideo_IsNamedWithHowToWatchIt()
    {
        var video = _photo with { Id = "7-42/mov", FileName = "holiday.mp4", MediaType = "video/mp4" };
        var message = Sent(video);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/holiday.mp4"]);

        var captured = await SendAsync([message]);

        var text = Text(captured[0]);
        text.ShouldContain("file_read");
        text.ShouldNotContain("cannot read this kind of file");
    }

    // To a model that sees neither video nor pictures it is what is heard in it, or nothing. A voice a browser
    // recorded is the same to such a model: file_read goes by the name, which is a video's.
    [Theory]
    [InlineData("holiday.mp4", "video/mp4")]
    [InlineData("voice.webm", "audio/webm")]
    public async Task ALandedVideo_ToAModelThatSeesNothing_IsNamedWithHowToHaveItsSound(string name, string mediaType)
    {
        var video = _photo with { Id = "7-42/mov", FileName = name, MediaType = mediaType };
        var message = Sent(video);
        message.SetSandboxPaths([$"/sandbox/uploads/7-42/turn/{name}"]);

        var written = Text((await SendAsync(
            [message], acceptsImages: false, acceptsAudio: false, soundWrittenDown: true, acceptsVideo: false))[0]);
        written.ShouldContain("file_read");
        written.ShouldContain("sound set to true");
        written.ShouldContain("written down");

        Text((await SendAsync([message], acceptsImages: false, acceptsAudio: false, acceptsVideo: false))[0])
            .ShouldNotContain("file_read");
    }

    // A photo stored before references were spelled one way still goes as a picture, named as providers take it.
    [Fact]
    public async Task AStoredPhotoNamedImageJpg_IsSentAsImageJpeg()
    {
        var message = Sent(_photo with { FileName = "photo.jpg", MediaType = "image/jpg" });

        var captured = await SendAsync([message]);

        captured[0].Contents.OfType<DataContent>().ShouldHaveSingleItem().MediaType.ShouldBe("image/jpeg");
    }

    // Landing is judged file by file: a video that failed to land beside a photo that did is named as out
    // of reach, never pointed at a sandbox copy that does not exist.
    [Fact]
    public async Task AVideoThatFailedToLand_BesideAPhotoThatDid_IsNotPointedAtASandboxCopy()
    {
        var video = _photo with { Id = "7-42/mov", FileName = "holiday.mp4", MediaType = "video/mp4" };
        var message = Sent(_photo, video);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/photo.png"]);
        message.SetLandingFailures(["holiday.mp4"]);

        var text = Text((await SendAsync([message]))[0]);

        text.ShouldNotContain("read its sandbox copy");
        text.ShouldContain("not on any filesystem you can reach");
    }

    [Fact]
    public async Task ALandedRecording_IsNamedWithHowToHearIt()
    {
        var note = _photo with { Id = "7-42/note", FileName = "note.m4a", MediaType = "audio/mp4" };
        var message = Sent(note);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/note.m4a"]);

        var text = Text((await SendAsync([message]))[0]);

        text.ShouldContain("file_read");
        text.ShouldContain("ten minutes");
        text.ShouldNotContain("cannot read this kind of file");
    }

    // A voice a browser recorded is WebM by its name and sound by its type: named as a recording to hear.
    [Fact]
    public async Task ALandedVoiceRecordedAsWebM_IsNamedWithHowToHearIt()
    {
        var voice = _photo with { Id = "7-42/voice", FileName = "voice.webm", MediaType = "audio/webm" };
        var message = Sent(voice);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/voice.webm"]);

        var text = Text((await SendAsync([message]))[0]);

        text.ShouldContain("The recording voice.webm");
        text.ShouldContain("ten minutes");
    }

    [Fact]
    public async Task ALandedRecording_ToAModelThatDoesNotHear_IsNamedAsOutOfItsReach()
    {
        var note = _photo with { Id = "7-42/note", FileName = "note.m4a", MediaType = "audio/mp4" };
        var message = Sent(note);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/note.m4a"]);

        var text = Text((await SendAsync([message], acceptsAudio: false))[0]);

        text.ShouldContain("cannot read this kind of file");
        text.ShouldNotContain("file_read");
    }

    [Fact]
    public async Task ALandedRecording_WhereAnotherModelWritesSoundDown_IsNamedWithHowToHaveThat()
    {
        var note = _photo with { Id = "7-42/note", FileName = "note.m4a", MediaType = "audio/mp4" };
        var message = Sent(note);
        message.SetSandboxPaths(["/sandbox/uploads/7-42/turn/note.m4a"]);

        var text = Text((await SendAsync([message], acceptsAudio: false, soundWrittenDown: true))[0]);

        text.ShouldContain("written down");
        text.ShouldContain("file_read");
        text.ShouldNotContain("cannot read this kind of file");
    }

    // A message mixing what the model takes and what it does not sends the one and names the other —
    // and still says some files are in front of it, or a shown photo's path reads as an errand to
    // read it again (jonas, 2026-10-18).
    [Fact]
    public async Task AMixedMessage_SendsWhatTheModelTakesAndNamesTheRest()
    {
        string[] paths = ["/sandbox/uploads/7-42/turn/photo.png", LandedArchive];
        var message = Sent(_photo, _archive);
        message.SetSandboxPaths(paths);

        var captured = await SendAsync([message]);

        captured[0].Contents.OfType<DataContent>().ShouldHaveSingleItem().MediaType.ShouldBe("image/png");
        _source.Fetched.ShouldBe([_photo.Id]);
        Text(captured[0]).ShouldContain("data.zip");
        Text(captured[0]).ShouldContain(AttachmentLanding.Describe(paths, AttachmentLanding.ShownHere.Some));
    }

    // An answer held to a schema cannot say the picture never reached it: an estimate would be
    // numbers for a meal the model never saw. Such a turn is refused before anything leaves.
    [Fact]
    public async Task AStructuredTurnWhoseOwnPhotoTheModelCannotSee_IsRefused()
    {
        var message = Sent(_photo);
        message.SetResponseFormat(new ResponseFormat
        {
            Name = "estimate", Schema = System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()
        });

        var refusal = await Should.ThrowAsync<AttachmentRefusedException>(
            () => SendAsync([message], acceptsImages: false));

        refusal.Message.ShouldContain("test-model");
        refusal.Message.ShouldContain("photo.png");
        _source.Fetched.ShouldBeEmpty();
    }

    // No model is sent a PDF as it was, so another model would not help: the refusal says what would.
    [Fact]
    public async Task AStructuredTurnWithAPdf_IsRefused_WithoutSendingThePersonToAnotherModel()
    {
        var message = Sent(_document);
        message.SetResponseFormat(new ResponseFormat
        {
            Name = "estimate", Schema = System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()
        });

        var refusal = await Should.ThrowAsync<AttachmentRefusedException>(() => SendAsync([message]));

        refusal.Message.ShouldContain("scan.pdf");
        refusal.Message.ShouldNotContain("Pick a different model");
    }

    private static string Text(ChatMessage message) =>
        string.Join("\n", message.Contents.OfType<TextContent>().Select(c => c.Text));

    private static ChatMessage Sent(params AttachmentReference[] attachments)
    {
        var message = new ChatMessage(ChatRole.User, "look at this");
        message.SetAttachments(attachments);
        message.SetAttachmentChannelId("signalr");
        return message;
    }

    private async Task<IReadOnlyList<ChatMessage>> SendAsync(
        IReadOnlyList<ChatMessage> messages, bool acceptsImages = true, bool acceptsDocuments = true,
        bool acceptsAudio = true, bool soundWrittenDown = false, bool acceptsVideo = true)
    {
        IReadOnlyList<ChatMessage> captured = [];
        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>(
                (msgs, _, _) => captured = msgs.ToList())
            .Returns(AsyncEnumerable.Empty<ChatResponseUpdate>());

        var sut = new OpenRouterChatClient(
            _innerClient.Object, "test-model",
            attachmentSource: _source,
            modelAcceptsImages: _ => acceptsImages,
            modelAcceptsAudio: _ => acceptsAudio,
            modelAcceptsDocuments: _ => acceptsDocuments,
            soundWrittenDown: soundWrittenDown,
            modelAcceptsVideo: _ => acceptsVideo);

        await foreach (var _ in sut.GetStreamingResponseAsync(messages))
        {
        }

        return captured;
    }

    private sealed class CountingAttachmentSource : IAttachmentSource
    {
        public List<string> Fetched { get; } = [];

        public Task<byte[]?> FetchAsync(
            string channelId, string? householdId, string attachmentId, ConversationContext? turn, CancellationToken ct)
        {
            Fetched.Add(attachmentId);
            return Task.FromResult<byte[]?>([1, 2, 3, 4]);
        }
    }
}