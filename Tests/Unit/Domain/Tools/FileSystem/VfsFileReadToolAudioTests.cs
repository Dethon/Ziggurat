using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// An audio read is a video read without the picture: a stretch made small, stored for the send, and an
// envelope naming the whole length and the stretch. A model that does not hear is told so before any
// byte is pulled: there are no stills to give it instead.
public class VfsFileReadToolAudioTests
{
    private const string NotePath = "/sandbox/uploads/note.m4a";
    private const string NoteRelative = "uploads/note.m4a";

    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly Mock<IFileSystemBackend> _backend = new();
    private readonly List<(string CallId, ReadImage Image)> _written = [];
    private readonly FakeReader _reader = new();
    private readonly FakeSoundListener _listener = new();
    private int _pulls;

    public VfsFileReadToolAudioTests()
    {
        _registry.Setup(r => r.Resolve(NotePath))
            .Returns(new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(_backend.Object, NoteRelative)));
        _backend.Setup(b => b.InfoAsync(NoteRelative, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = NoteRelative, Size = 4 }));
        _backend.Setup(b => b.ReadChunksAsync(NoteRelative, It.IsAny<CancellationToken>()))
            .Returns(Chunks);
    }

    [Fact]
    public async Task AnAudioFile_AnswersItsEnvelopeAndStoresTheClipAlone()
    {
        var result = await Tool().RunAsync(NotePath, offset: 600, limit: 120);

        var envelope = FsAudioReadResult.TryRead(result).ShouldNotBeNull();
        envelope.Shown.ShouldBeTrue();
        envelope.MediaType.ShouldBe("audio/mp4");
        envelope.DurationSeconds.ShouldBe(900);
        (envelope.FromSeconds, envelope.ToSeconds).ShouldBe((600d, 720d));
        envelope.ClipBytes.ShouldBe(3);
        envelope.Note!.ShouldContain("offset 720");
        _reader.Asked.ShouldBe(new MediaAsk(600, 120));
        _written.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            w => w.CallId.ShouldBe("call-1"),
            w => w.Image.MediaType.ShouldBe("audio/mpeg"));
        // Neither of the other envelopes recognises an audio read.
        FsVideoReadResult.TryRead(result).ShouldBeNull();
        FsImageReadResult.TryRead(result).ShouldBeNull();
    }

    [Fact]
    public async Task AModelThatDoesNotHear_IsToldSo_BeforeAnyByteIsPulled()
    {
        var envelope = FsAudioReadResult.TryRead(await Tool(hears: false).RunAsync(NotePath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("does not accept audio");
        _pulls.ShouldBe(0);
    }

    // Where the turn's model is not played sound, one that hears writes it down: text in the answer itself,
    // with nothing kept for a later request to play.
    [Fact]
    public async Task AModelThatDoesNotHear_IsToldWhatAnotherHeard()
    {
        _listener.Answer = "[602] Speaker 1: Good morning.";

        var envelope = FsAudioReadResult.TryRead(await Tool(hears: false, _listener).RunAsync(NotePath, offset: 600, limit: 120))!;

        envelope.Heard.ShouldBe("[602] Speaker 1: Good morning.");
        (envelope.FromSeconds, envelope.ToSeconds, envelope.DurationSeconds).ShouldBe((600d, 720d, 900d));
        envelope.Shown.ShouldBeFalse();
        envelope.ClipBytes.ShouldBeNull();
        envelope.Note!.ShouldContain("another model");
        envelope.Note!.ShouldContain("offset 720");
        _listener.Asked!.Value.From.ShouldBe(600);
        _listener.Asked!.Value.Mp3.ShouldBe([1, 2, 3]);
        _written.ShouldBeEmpty();
    }

    // What it wants to know goes with the recording. The one asked hears the stretch alone, so a time in its
    // answer is the stretch's, which the note says where that is not the file's too.
    [Theory]
    [InlineData(null, false)]
    [InlineData(600, true)]
    public async Task WhatAModelThatDoesNotHearWantsToKnow_IsAskedOfTheOneThatDoes(int? offset, bool timesDiffer)
    {
        _listener.Answer = "[602] a bang\n\nIt has no pitch.";

        var envelope = FsAudioReadResult.TryRead(
            await Tool(hears: false, _listener).RunAsync(NotePath, offset, listenFor: " Is there a pitch? "))!;

        _listener.Asked!.Value.Question.ShouldBe("Is there a pitch?");
        envelope.Heard.ShouldBe("[602] a bang\n\nIt has no pitch.");
        envelope.Note!.ShouldContain("listenFor");
        envelope.Note!.Contains("counts from second 600").ShouldBe(timesDiffer);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task ARecordingReadWithNoQuestion_IsWrittenDownWithNone(string? asked)
    {
        _listener.Answer = "[0] a bang";

        var envelope = FsAudioReadResult.TryRead(await Tool(hears: false, _listener).RunAsync(NotePath, listenFor: asked))!;

        _listener.Asked!.Value.Question.ShouldBeNull();
        envelope.Note!.ShouldNotContain("listenFor");
    }

    [Fact]
    public async Task ARecordingNobodyCouldWriteDown_IsToldSo()
    {
        var envelope = FsAudioReadResult.TryRead(await Tool(hears: false, _listener).RunAsync(NotePath))!;

        (envelope.Shown, envelope.Heard).ShouldBe((false, null));
        envelope.Note!.ShouldContain("could not be written down");
    }

    [Fact]
    public async Task AModelThatHears_IsPlayedTheRecording_AndNobodyElseIsAsked()
    {
        var envelope = FsAudioReadResult.TryRead(
            await Tool(hears: true, _listener).RunAsync(NotePath, listenFor: "Is there a pitch?"))!;

        envelope.Shown.ShouldBeTrue();
        _listener.Asked.ShouldBeNull();
        // Which of the two it is, it cannot know beforehand: a question nobody was asked is its own to answer.
        envelope.Note!.ShouldContain("listenFor went to nobody");
    }

    [Fact]
    public async Task AHostWithNoAudioReader_SaysItCannotPlayAudio()
    {
        var tool = new VfsFileReadTool(_registry.Object, Support() with { Audio = null });

        var envelope = FsAudioReadResult.TryRead(await tool.RunAsync(NotePath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("cannot play audio");
        _pulls.ShouldBe(0);
    }

    [Theory]
    [InlineData("/a.mp3", "audio/mpeg")]
    [InlineData("/a.m4a", "audio/mp4")]
    [InlineData("/a.aac", "audio/aac")]
    [InlineData("/a.wav", "audio/wav")]
    [InlineData("/a.ogg", "audio/ogg")]
    [InlineData("/a.oga", "audio/ogg")]
    [InlineData("/a.opus", "audio/ogg")]
    [InlineData("/a.flac", "audio/flac")]
    [InlineData("/A.MP3", "audio/mpeg")]
    public void EveryContainerTheReaderOpens_IsAudio(string path, string mediaType) =>
        AudioFileKinds.MediaTypeFor(path).ShouldBe(mediaType);

    [Theory]
    [InlineData("/a.mp4")]
    [InlineData("/a.mid")]
    public void AnythingElse_IsNoAudio(string path) => AudioFileKinds.MediaTypeFor(path).ShouldBeNull();

    private VfsFileReadTool Tool(bool hears = true, ISoundListener? listener = null) =>
        new(_registry.Object, Support() with { Inputs = () => ModelInputs.Everything() with { Audio = hears }, Listener = () => listener });

    private ReadImageSupport Support() => new()
    {
        Store = new RecordingStore(_written),
        Audio = _reader,
        CurrentCallId = () => "call-1",
        CurrentConversationId = () => "conv-1"
    };

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(
        string _, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        _pulls++;
        yield return new byte[] { 1, 2, 3, 4 };
    }

    private sealed class FakeReader : IMediaReader
    {
        public MediaAsk? Asked { get; private set; }

        public double WindowSeconds => 600;

        public long MaxSourceBytes => 1_000;

        public async Task<MediaReading> ReadAsync(
            IAsyncEnumerable<ReadOnlyMemory<byte>> source, MediaAsk ask, CancellationToken ct)
        {
            Asked = ask;
            await foreach (var _ in source.WithCancellation(ct))
            {
            }

            return new MediaReading.Made(
                900, ask.FromSeconds, ask.FromSeconds + (ask.LengthSeconds ?? 600), [1, 2, 3], []);
        }
    }

    private sealed class RecordingStore(List<(string CallId, ReadImage Image)> written) : IReadImageStore
    {
        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            written.Add((callId, image));
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult<ReadImage?>(null);

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct) => Task.CompletedTask;
    }
}