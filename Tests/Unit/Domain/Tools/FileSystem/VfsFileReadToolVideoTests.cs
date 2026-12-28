using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// A video read is a stretch of the video made small, shown to the model as a clip or as stills: the
// tool answers an envelope naming the whole length and the stretch, and the made clip and stills go to
// the store the send reads back. offset and limit are seconds here.
public class VfsFileReadToolVideoTests
{
    private const string VideoPath = "/sandbox/uploads/holiday.mp4";
    private const string VideoRelative = "uploads/holiday.mp4";

    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly Mock<IFileSystemBackend> _backend = new();
    private readonly RecordingStore _store = new();
    private readonly FakeReader _reader = new();
    private int _pulls;

    public VfsFileReadToolVideoTests()
    {
        _registry.Setup(r => r.Resolve(VideoPath))
            .Returns(new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(_backend.Object, VideoRelative)));
        _backend.Setup(b => b.InfoAsync(VideoRelative, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = VideoRelative, Size = 4 }));
        _backend.Setup(b => b.ReadChunksAsync(VideoRelative, It.IsAny<CancellationToken>()))
            .Returns(Chunks);
    }

    [Fact]
    public async Task AVideo_AnswersTheEnvelopeAndStoresTheClipAndItsStills()
    {
        var result = await Tool().RunAsync(VideoPath);

        var envelope = FsVideoReadResult.TryRead(result).ShouldNotBeNull();
        envelope.Shown.ShouldBeTrue();
        envelope.FilePath.ShouldBe(VideoPath);
        envelope.MediaType.ShouldBe("video/mp4");
        envelope.DurationSeconds.ShouldBe(42);
        (envelope.FromSeconds, envelope.ToSeconds).ShouldBe((0d, 42d));
        envelope.ClipBytes.ShouldBe(3);
        envelope.Stills.ShouldBe(2);
        envelope.StillBytes.ShouldBe(4);
        _store.Written.Select(w => (w.CallId, w.Image.MediaType)).ShouldBe(
            [("call-1", "video/mp4"), ("call-1#0", "image/jpeg"), ("call-1#1", "image/jpeg")]);
        _store.Written.ShouldAllBe(w => w.ConversationId == "conv-1" && w.Image.VirtualPath == VideoPath);
        // An image read's envelope must not recognise a video read, nor the other way round.
        FsImageReadResult.TryRead(result).ShouldBeNull();
    }

    [Fact]
    public async Task OffsetAndLimit_AreTheSecondsTheStretchStartsAtAndRuns()
    {
        await Tool().RunAsync(VideoPath, offset: 30, limit: 10);

        _reader.Asked.ShouldBe(new MediaAsk(30, 10));
    }

    [Fact]
    public async Task AStretchShorterThanTheVideo_SaysWhereTheNextOneStarts()
    {
        _reader.Answer = new MediaReading.Made(185, 0, 60, [1, 2, 3], []);

        var envelope = FsVideoReadResult.TryRead(await Tool().RunAsync(VideoPath))!;

        envelope.Note.ShouldNotBeNull();
        envelope.Note.ShouldContain("offset 60");
        envelope.Note.ShouldContain("185");
    }

    [Fact]
    public async Task AModelThatTakesNeitherVideoNorPictures_IsToldSo_BeforeAnyByteIsPulled()
    {
        var envelope = FsVideoReadResult.TryRead(
            await Tool(acceptsVideo: false, acceptsImages: false).RunAsync(VideoPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("does not accept video");
        _pulls.ShouldBe(0);
        _reader.Asked.ShouldBeNull();
    }

    // It may still have what is heard: the video is read as the recording it holds, and nothing is made of its
    // picture.
    [Fact]
    public async Task AModelThatTakesNeither_IsToldWhatIsHeard_WhereItAsks()
    {
        _audio.Answer = new MediaReading.Made(900, 10, 610, [5, 6, 7], []);
        _listener.Answer = "[12] two beeps";

        var envelope = FsAudioReadResult.TryRead(
            await Tool(acceptsVideo: false, acceptsImages: false, hears: false, listener: _listener)
                .RunAsync(VideoPath, offset: 10, sound: true)).ShouldNotBeNull();

        (envelope.MediaType, envelope.Heard).ShouldBe(("audio/mp4", "[12] two beeps"));
        (envelope.FromSeconds, envelope.ToSeconds).ShouldBe((10d, 610d));
        envelope.Note!.ShouldContain("does not accept video or images");
        envelope.Note!.ShouldContain("another model");
        envelope.Note!.ShouldContain("offset 610");
        _audio.Asked.ShouldBe(new MediaAsk(10));
        _reader.Asked.ShouldBeNull();
        _store.Written.ShouldBeEmpty();
    }

    [Fact]
    public async Task AModelThatHearsAndSeesNothing_IsPlayedTheSound_WhereItAsks()
    {
        _audio.Answer = new MediaReading.Made(42, 0, 42, [5, 6, 7], []);

        var envelope = FsAudioReadResult.TryRead(
            await Tool(acceptsVideo: false, acceptsImages: false).RunAsync(VideoPath, sound: true)).ShouldNotBeNull();

        envelope.Shown.ShouldBeTrue();
        envelope.Note!.ShouldContain("does not accept video or images");
        _store.Written.ShouldHaveSingleItem().Image.MediaType.ShouldBe("audio/mpeg");
    }

    // Unasked, it costs nobody a byte; the refusal says the sound can be had, and only where it can.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AModelThatTakesNeither_IsToldItMayAskForTheSound_WhereThatCanBeGiven(bool written)
    {
        var tool = Tool(acceptsVideo: false, acceptsImages: false, hears: false, listener: written ? _listener : null);

        var unasked = FsVideoReadResult.TryRead(await tool.RunAsync(VideoPath))!;

        unasked.Shown.ShouldBeFalse();
        unasked.Note!.Contains("with sound").ShouldBe(written);
        if (!written)
        {
            FsVideoReadResult.TryRead(await tool.RunAsync(VideoPath, sound: true))!.Note!.ShouldContain("does not accept video");
        }

        _pulls.ShouldBe(0);
    }

    private readonly FakeReader _audio = new();

    // The same read without it is refused, so the way on says to set it again.
    [Fact]
    public async Task ReadingOnFromSoundAlone_SaysToAskForTheSoundAgain()
    {
        _audio.Answer = new MediaReading.Made(900, 0, 600, [1], []);

        var read = FsAudioReadResult.TryRead(
            await Tool(acceptsVideo: false, acceptsImages: false).RunAsync(VideoPath, sound: true)).ShouldNotBeNull();

        read.Note!.ShouldContain("Read again with offset 600 and sound set to true");
    }

    // A clip a picture model would never be sent is never made or kept: the reader is asked for stills
    // alone, and only they are stored.
    [Fact]
    public async Task AModelThatOnlySeesPictures_StillReadsTheVideo_ForItsStillsAlone()
    {
        _reader.Answer = new MediaReading.Made(42, 0, 42, null, [new MediaStill(1, [9, 9]), new MediaStill(30, [8, 8])]);

        var envelope = FsVideoReadResult.TryRead(await Tool(acceptsVideo: false).RunAsync(VideoPath))!;

        envelope.Shown.ShouldBeTrue();
        envelope.ClipBytes.ShouldBeNull();
        envelope.Stills.ShouldBe(2);
        _reader.Asked!.StillsOnly.ShouldBeTrue();
        _store.Written.Select(w => w.CallId).ShouldBe(["call-1#0", "call-1#1"]);
    }

    // How often and how large the frames are is the model's to choose, and each is told by its moment.
    [Fact]
    public async Task AFrameRateAndSize_ReachTheReader_AndTheEnvelopeSaysWhenEachFrameIs()
    {
        _reader.Answer = new MediaReading.Made(42, 10, 11, null, [new MediaStill(10, [9, 9]), new MediaStill(10.5, [8, 8])]);

        var envelope = FsVideoReadResult.TryRead(await Tool(acceptsVideo: false)
            .RunAsync(VideoPath, offset: 10, limit: 1, framesPerSecond: 2, frameSize: 512))!;

        _reader.Asked.ShouldBe(new MediaAsk(10, 1) { StillsOnly = true, FramesPerSecond = 2, FrameSize = 512 });
        envelope.StillSeconds.ShouldBe([10, 10.5]);
    }

    // Frames with their sound played beside them, to a model that hears.
    [Fact]
    public async Task SoundAskedFor_IsStoredBesideTheFrames_ForAModelThatHears()
    {
        _reader.Answer = _withSound;

        var envelope = FsVideoReadResult.TryRead(await Tool(acceptsVideo: false).RunAsync(VideoPath, sound: true))!;

        _reader.Asked.ShouldBe(new MediaAsk { StillsOnly = true, Sound = true });
        envelope.SoundBytes.ShouldBe(3);
        envelope.Heard.ShouldBeNull();
        var sound = _store.Written.Single(w => w.CallId == "call-1#sound").Image;
        sound.MediaType.ShouldBe("audio/mpeg");
        sound.Bytes.ShouldBe([5, 6, 7]);
    }

    [Fact]
    public async Task SoundAskedFor_IsWrittenDown_ForAModelThatDoesNotHear()
    {
        _reader.Answer = _withSound;
        _listener.Answer = "[12] two beeps";

        var envelope = FsVideoReadResult.TryRead(
            await Tool(acceptsVideo: false, hears: false, listener: _listener).RunAsync(VideoPath, offset: 10, sound: true))!;

        envelope.Shown.ShouldBeTrue();
        envelope.Heard.ShouldBe("[12] two beeps");
        envelope.SoundBytes.ShouldBeNull();
        envelope.Note!.ShouldContain("another model");
        _listener.Asked!.Value.From.ShouldBe(10);
        _listener.Asked!.Value.Mp3.ShouldBe([5, 6, 7]);
        _store.Written.ShouldAllBe(w => w.Image.MediaType == "image/jpeg");
    }

    // Whoever asks about the sound wants it.
    [Fact]
    public async Task AQuestionAboutAVideosSound_AsksForTheSoundToo()
    {
        _reader.Answer = _withSound;
        _listener.Answer = "[12] two beeps\n\nBoth of one pitch.";

        var envelope = FsVideoReadResult.TryRead(
            await Tool(acceptsVideo: false, hears: false, listener: _listener).RunAsync(VideoPath, listenFor: "Do they differ?"))!;

        envelope.Heard.ShouldBe("[12] two beeps\n\nBoth of one pitch.");
        envelope.Note!.ShouldContain("listenFor");
        _listener.Asked!.Value.Question.ShouldBe("Do they differ?");
    }

    // Played to it in the clip or beside the frames, and neither where the stretch has none.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task AQuestionFromAModelPlayedTheSound_IsLeftToIt(bool watches, bool soundApart, bool left)
    {
        if (!watches)
        {
            _reader.Answer = _withSound with { Sound = soundApart ? _withSound.Sound : null };
        }

        var envelope = FsVideoReadResult.TryRead(
            await Tool(acceptsVideo: watches, listener: _listener).RunAsync(VideoPath, listenFor: "Do they differ?"))!;

        _listener.Asked.ShouldBeNull();
        (envelope.Note?.Contains("listenFor went to nobody") ?? false).ShouldBe(left);
    }

    // One that watches video and hears has the sound in the clip. One that watches and does not hear has not.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AClipsOwnSound_IsEnoughForAModelThatHearsIt(bool hears, bool apart)
    {
        await Tool(acceptsVideo: true, hears: hears, listener: _listener).RunAsync(VideoPath, sound: true);

        _reader.Asked!.Sound.ShouldBe(apart);
    }

    [Fact]
    public async Task SoundThatCannotBeHad_IsSaid_AndTheFramesShownAllTheSame()
    {
        // A video with none.
        var silent = FsVideoReadResult.TryRead(await Tool(acceptsVideo: false).RunAsync(VideoPath, sound: true))!;
        (silent.Shown, silent.SoundBytes).ShouldBe((true, null));
        silent.Note!.ShouldContain("no sound in this stretch");

        // Nobody to write it down: it is not even made.
        var unheard = FsVideoReadResult.TryRead(await Tool(acceptsVideo: false, hears: false).RunAsync(VideoPath, sound: true))!;
        unheard.Shown.ShouldBeTrue();
        unheard.Note!.ShouldContain("does not accept audio");
        _reader.Asked!.Sound.ShouldBeFalse();

        // One that did not answer.
        _reader.Answer = _withSound;
        var failed = FsVideoReadResult.TryRead(
            await Tool(acceptsVideo: false, hears: false, listener: _listener).RunAsync(VideoPath, sound: true))!;
        failed.Shown.ShouldBeTrue();
        failed.Note!.ShouldContain("could not be written down");
    }

    private static readonly MediaReading.Made _withSound =
        new(42, 10, 42, null, [new MediaStill(10, [9, 9])]) { Sound = [5, 6, 7] };

    private readonly FakeSoundListener _listener = new();

    // A rate of nothing is no rate, not a division by it.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ARateOrSizeOfNothing_IsNoneAsked(int asked)
    {
        await Tool(acceptsVideo: false).RunAsync(VideoPath, framesPerSecond: asked, frameSize: asked);

        _reader.Asked.ShouldBe(new MediaAsk { StillsOnly = true });
    }

    [Fact]
    public async Task AHostWithNoReader_SaysItCannotShowVideos()
    {
        var tool = new VfsFileReadTool(_registry.Object, Support() with { Videos = null });

        var envelope = FsVideoReadResult.TryRead(await tool.RunAsync(VideoPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("cannot show videos");
        _pulls.ShouldBe(0);
    }

    [Fact]
    public async Task AVideoOverTheCeiling_IsRefusedByTheStatAlone()
    {
        _reader.MaxSourceBytes = 3;
        var tool = Tool();

        var envelope = FsVideoReadResult.TryRead(await tool.RunAsync(VideoPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.SizeBytes.ShouldBe(4);
        envelope.Note!.ShouldContain("3-byte");
        _pulls.ShouldBe(0);
    }

    // A mount that cannot stat is pulled only to the ceiling: the reader is handed no more, and the
    // video is refused naming the floor of its size rather than read from a cut-off file — the pull
    // fails rather than ends, so the reader never takes the cut-off file for the whole one.
    [Fact]
    public async Task AMountThatCannotStat_IsPulledOnlyToTheCeiling()
    {
        _backend.Setup(b => b.InfoAsync(VideoRelative, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException());
        _backend.Setup(b => b.ReadChunksAsync(VideoRelative, It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) => ManyChunks(ct));
        _reader.MaxSourceBytes = 10;

        var envelope = FsVideoReadResult.TryRead(await Tool().RunAsync(VideoPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("at least 12 bytes");
        _reader.Received.ShouldBe(8);
        _reader.ReadToTheEnd.ShouldBeFalse();
        _pulls.ShouldBe(3);
        _store.Written.ShouldBeEmpty();
    }

    // A video file holding only sound is the recording it is: answered as one, its clip stored as sound.
    [Fact]
    public async Task AVideoFileHoldingOnlySound_IsAnsweredAsARecording()
    {
        _reader.Answer = new MediaReading.Heard(new MediaReading.Made(90, 0, 90, [1, 2, 3], []));

        var result = await Tool().RunAsync(VideoPath);

        FsVideoReadResult.TryRead(result).ShouldBeNull();
        var envelope = FsAudioReadResult.TryRead(result).ShouldNotBeNull();
        envelope.Shown.ShouldBeTrue();
        envelope.MediaType.ShouldBe("audio/mp4");
        (envelope.FromSeconds, envelope.ToSeconds).ShouldBe((0d, 90d));
        _store.Written.ShouldHaveSingleItem().Image.MediaType.ShouldBe("audio/mpeg");
    }

    [Fact]
    public async Task AVideoFileHoldingOnlySound_ToAModelThatDoesNotHear_IsToldSo()
    {
        _reader.Answer = new MediaReading.Heard(new MediaReading.Made(90, 0, 90, [1, 2, 3], []));
        var tool = new VfsFileReadTool(_registry.Object, Support() with { Inputs = () => ModelInputs.Everything() with { Audio = false } });

        var envelope = FsAudioReadResult.TryRead(await tool.RunAsync(VideoPath)).ShouldNotBeNull();

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("does not accept audio");
        _store.Written.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReadersRefusal_ReachesTheModelAsItsNote()
    {
        _reader.Answer = new MediaReading.Refused("The video is 42 seconds long; offset 90 is past its end.", 42);

        var envelope = FsVideoReadResult.TryRead(await Tool().RunAsync(VideoPath, offset: 90))!;

        envelope.Shown.ShouldBeFalse();
        envelope.DurationSeconds.ShouldBe(42);
        envelope.Note.ShouldBe("The video is 42 seconds long; offset 90 is past its end.");
        _store.Written.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/sandbox/a.mov", "video/quicktime")]
    [InlineData("/sandbox/a.webm", "video/webm")]
    [InlineData("/sandbox/a.mkv", "video/x-matroska")]
    [InlineData("/sandbox/A.MP4", "video/mp4")]
    [InlineData("/sandbox/a.m4v", "video/mp4")]
    public void EveryContainerTheReaderOpens_IsAVideo(string path, string mediaType) =>
        VideoFileKinds.MediaTypeFor(path).ShouldBe(mediaType);

    [Theory]
    [InlineData("/sandbox/a.avi")]
    [InlineData("/sandbox/a.mp3")]
    public void AContainerTheReaderDoesNotOpen_IsNoVideo(string path) =>
        VideoFileKinds.MediaTypeFor(path).ShouldBeNull();

    private VfsFileReadTool Tool(
        bool acceptsVideo = true, bool acceptsImages = true, bool hears = true, ISoundListener? listener = null) =>
        new(_registry.Object, Support() with
        {
            Inputs = () => ModelInputs.Everything() with { Images = acceptsImages, Video = acceptsVideo, Audio = hears },
            Listener = () => listener
        });

    private ReadImageSupport Support() => new()
    {
        Store = _store,
        Videos = _reader,
        Audio = _audio,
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

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ManyChunks([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        for (var i = 0; i < 100 && !ct.IsCancellationRequested; i++)
        {
            _pulls++;
            yield return new byte[4];
        }
    }

    private sealed class FakeReader : IMediaReader
    {
        public MediaAsk? Asked { get; private set; }

        public long Received { get; private set; }

        public bool ReadToTheEnd { get; private set; }

        public long MaxSourceBytes { get; set; } = 1_000;

        public MediaReading Answer { get; set; } =
            new MediaReading.Made(42, 0, 42, [1, 2, 3], [new MediaStill(1, [9, 9]), new MediaStill(30, [8, 8])]);

        public double WindowSeconds => 60;

        public async Task<MediaReading> ReadAsync(
            IAsyncEnumerable<ReadOnlyMemory<byte>> source, MediaAsk ask, CancellationToken ct)
        {
            Asked = ask;
            await foreach (var chunk in source.WithCancellation(ct))
            {
                Received += chunk.Length;
            }

            ReadToTheEnd = true;
            return Answer;
        }
    }

    private sealed class RecordingStore : IReadImageStore
    {
        public List<(string ConversationId, string CallId, ReadImage Image)> Written { get; } = [];

        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            Written.Add((conversationId, callId, image));
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult<ReadImage?>(null);

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct) => Task.CompletedTask;
    }
}