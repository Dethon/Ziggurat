using System.Runtime.CompilerServices;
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
        _reader.Asked.ShouldBe((600d, (double?)120d));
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

    private VfsFileReadTool Tool(bool hears = true) =>
        new(_registry.Object, Support() with { ModelAcceptsAudio = () => hears });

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
        public (double From, double? Length)? Asked { get; private set; }

        public bool StillsOnly { get; private set; }

        public double WindowSeconds => 600;

        public long MaxSourceBytes => 1_000;

        public async Task<MediaReading> ReadAsync(
            IAsyncEnumerable<ReadOnlyMemory<byte>> source, double fromSeconds, double? lengthSeconds, bool stillsOnly,
            CancellationToken ct)
        {
            Asked = (fromSeconds, lengthSeconds);
            StillsOnly = stillsOnly;
            await foreach (var _ in source.WithCancellation(ct))
            {
            }

            return new MediaReading.Made(900, fromSeconds, fromSeconds + (lengthSeconds ?? 600), [1, 2, 3], []);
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