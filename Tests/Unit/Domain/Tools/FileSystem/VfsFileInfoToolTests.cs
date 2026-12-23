using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// file_info of a video says what the file says of itself too, so a model knows how it is worth reading
// before it reads it. It stays a cheap check: a reader is handed the file from wherever it asks, and
// anything that goes wrong there leaves the plain answer.
public class VfsFileInfoToolTests
{
    private const string Video = "/sandbox/uploads/holiday.mp4";

    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly Mock<IFileSystemBackend> _backend = new();
    private readonly FakeReader _reader = new();
    private FsInfoResult _stat = new() { Exists = true, Path = "x", IsDirectory = false, Size = 9_000_000_000 };

    public VfsFileInfoToolTests()
    {
        _registry.Setup(r => r.Resolve(It.IsAny<string>()))
            .Returns(new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(_backend.Object, "uploads/file")));
        _backend.Setup(b => b.InfoAsync("uploads/file", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FsResult<FsInfoResult>.Ok(_stat));
        _backend.Setup(b => b.ReadChunksFromAsync("uploads/file", 7, It.IsAny<CancellationToken>()))
            .Returns(One([1, 2, 3]));
    }

    // Whatever its size: only as much is pulled as the reader asks for.
    [Fact]
    public async Task AVideo_SaysItsLengthItsSizeAndWhetherItHasSound()
    {
        var info = await Tool().RunAsync(Video);

        info["path"]!.GetValue<string>().ShouldBe(Video);
        info["size"]!.GetValue<long>().ShouldBe(9_000_000_000);
        info["video"]!.ToJsonString().ShouldBe(
            """{"durationSeconds":42.5,"width":1080,"height":1920,"framesPerSecond":29.97,"hasSound":true}""");
        _reader.Size.ShouldBe(9_000_000_000);
        _reader.Pulled.ShouldBe([1, 2, 3]);
    }

    [Theory]
    [InlineData("/sandbox/notes.md")]
    [InlineData("/sandbox/voice.mp3")]
    public async Task AnyOtherFile_IsAnsweredAsItWas(string path)
    {
        var info = await Tool().RunAsync(path);

        info.AsObject().ContainsKey("video").ShouldBeFalse();
        _reader.Size.ShouldBeNull();
    }

    [Fact]
    public async Task WhatIsNotThere_OrIsAFolder_OrEmpty_IsNotLookedInto()
    {
        FsInfoResult[] stats =
        [
            new() { Exists = false, Path = "x" },
            new() { Exists = true, Path = "x", IsDirectory = true },
            new() { Exists = true, Path = "x", IsDirectory = false, Size = 0 },
            new() { Exists = true, Path = "x", IsDirectory = false }
        ];
        foreach (var stat in stats)
        {
            _stat = stat;
            (await Tool().RunAsync(Video)).AsObject().ContainsKey("video").ShouldBeFalse();
        }

        _reader.Size.ShouldBeNull();
    }

    [Fact]
    public async Task AFileThatSaysNothing_OrCannotBeReadThere_KeepsThePlainAnswer()
    {
        _reader.Answer = null;
        await plainAsync();

        _reader.Failure = new NotSupportedException("no bytes here");
        await plainAsync();

        _reader.Failure = new FileSystemOperationException(ToolError.Result(ToolError.Codes.PermissionDenied, "no"));
        await plainAsync();

        // What a broken mount sends.
        _reader.Failure = new FormatException("not base64");
        await plainAsync();

        (await new VfsFileInfoTool(_registry.Object).RunAsync(Video)).AsObject().ContainsKey("video").ShouldBeFalse();

        async Task plainAsync()
        {
            var info = await Tool().RunAsync(Video);
            info["exists"]!.GetValue<bool>().ShouldBeTrue();
            info.AsObject().ContainsKey("video").ShouldBeFalse();
        }
    }

    [Fact]
    public async Task ATurnStopped_StopsTheLook()
    {
        _reader.Failure = new OperationCanceledException();

        await Should.ThrowAsync<OperationCanceledException>(
            () => Tool().RunAsync(Video, cancellationToken: new CancellationToken(canceled: true)));
    }

    private VfsFileInfoTool Tool() => new(_registry.Object, new ReadImageSupport { Videos = _reader });

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> One(byte[] bytes)
    {
        await Task.Yield();
        yield return bytes;
    }

    private sealed class FakeReader : IMediaReader
    {
        public FsVideoInfo? Answer { get; set; } = new()
        {
            DurationSeconds = 42.5, Width = 1080, Height = 1920, FramesPerSecond = 29.97, HasSound = true
        };

        public Exception? Failure { get; set; }
        public long? Size { get; private set; }
        public byte[] Pulled { get; private set; } = [];

        public double WindowSeconds => 60;
        public long MaxSourceBytes => 1000;

        public async Task<FsVideoInfo?> DescribeAsync(MediaSource source, CancellationToken ct)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Size = source.SizeBytes;
            Pulled = [.. (await source.From(7).ToListAsync(ct)).SelectMany(chunk => chunk.ToArray())];
            return Answer;
        }

        public Task<MediaReading> ReadAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> source, MediaAsk ask, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}