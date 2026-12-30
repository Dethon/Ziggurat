using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// Showing a file puts it in front of the person, never the model: its bytes rest under the call for the
// reply to hand each channel, and the answer is an envelope no read of the model's recognises.
public class VfsFileShowToolTests
{
    private const string ReportPath = "/sandbox/out/report.xlsx";
    private const string ReportRelative = "out/report.xlsx";
    private const string PagePath = "/sandbox/out/week.html";

    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly Mock<IFileSystemBackend> _backend = new();
    private readonly List<(string ConversationId, string Key, ReadImage File)> _written = [];
    private long _size = 4;
    private int _pulls;

    public VfsFileShowToolTests()
    {
        _registry.Setup(r => r.Resolve(ReportPath))
            .Returns(new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(_backend.Object, ReportRelative)));
        _registry.Setup(r => r.Resolve(PagePath))
            .Returns(new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(_backend.Object, ReportRelative)));
        _backend.Setup(b => b.InfoAsync(ReportRelative, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = ReportRelative, Size = _size }));
        _backend.Setup(b => b.ReadChunksAsync(ReportRelative, It.IsAny<CancellationToken>()))
            .Returns(Chunks);
    }

    [Fact]
    public async Task AFile_IsKeptUnderItsCallForThePerson_AndAnsweredAsShownToThem()
    {
        var result = await Tool().RunAsync(ReportPath);

        var envelope = FsShownFileResult.TryRead(result).ShouldNotBeNull();
        envelope.ShownToPerson.ShouldBeTrue();
        (envelope.FilePath, envelope.FileName, envelope.SizeBytes).ShouldBe((ReportPath, "report.xlsx", 4));
        envelope.MediaType.ShouldBe("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        var written = _written.ShouldHaveSingleItem();
        (written.ConversationId, written.Key).ShouldBe(("conv-1", "call-1#shown"));
        written.File.Bytes.ShouldBe([1, 2, 3, 4]);
        // The model was shown nothing: no read's envelope recognises it, so nothing is hydrated for it.
        FsImageReadResult.TryRead(result).ShouldBeNull();
        FsDocumentReadResult.TryRead(result).ShouldBeNull();
        FsVideoReadResult.TryRead(result).ShouldBeNull();
        FsAudioReadResult.TryRead(result).ShouldBeNull();
    }

    [Theory]
    [InlineData("/sandbox/a.png", "image/png")]
    [InlineData("/sandbox/a.PDF", "application/pdf")]
    [InlineData("/sandbox/a.mp4", "video/mp4")]
    [InlineData("/sandbox/a.md", "text/markdown")]
    [InlineData("/sandbox/a.csv", "text/csv")]
    [InlineData("/sandbox/a.unheard-of", "application/octet-stream")]
    [InlineData("/sandbox/Makefile", "application/octet-stream")]
    public void AFilesKind_IsReadOffItsName(string path, string mediaType) =>
        VfsFileShowTool.MediaTypeFor(path).ShouldBe(mediaType);

    // What is kept is the page as it will be drawn, so its size is that one's; the file in the mount is not touched.
    [Fact]
    public async Task APageTheReaderDraws_IsKeptAsItDrawsIt_AndAnsweredAsAVisual()
    {
        var result = await Tool(new VisualReading.Drawn([9, 9, 9, 9, 9, 9])).RunAsync(PagePath);

        var envelope = FsShownFileResult.TryRead(result).ShouldNotBeNull();
        (envelope.ShownToPerson, envelope.Visual, envelope.MediaType, envelope.SizeBytes, envelope.Note)
            .ShouldBe((true, true, "text/html", 6, null));
        _written.ShouldHaveSingleItem().File.Bytes.ShouldBe([9, 9, 9, 9, 9, 9]);
    }

    // Shown all the same, as it was written: the model learns why it was not drawn, and what would be.
    [Fact]
    public async Task APageTheReaderCannotDraw_IsShownAsTheFileItIs_WithTheReason()
    {
        var result = await Tool(new VisualReading.AFile("it has a script")).RunAsync(PagePath);

        var envelope = FsShownFileResult.TryRead(result).ShouldNotBeNull();
        (envelope.ShownToPerson, envelope.Visual, envelope.SizeBytes).ShouldBe((true, false, 4));
        envelope.Note.ShouldNotBeNull().ShouldContain("it has a script");
        _written.ShouldHaveSingleItem().File.Bytes.ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task AnyOtherFile_IsNeverAskedAbout_AndSaysNothingOfVisuals()
    {
        var result = await Tool(new VisualReading.Drawn([9])).RunAsync(ReportPath);

        result.AsObject().ContainsKey("visual").ShouldBeFalse();
        _written.ShouldHaveSingleItem().File.Bytes.ShouldBe([1, 2, 3, 4]);
    }

    // A host with no reader of pages, and an answer kept from before there was one.
    [Fact]
    public async Task APageWithNobodyToReadIt_IsAFileAsItAlwaysWas()
    {
        var result = await Tool().RunAsync(PagePath);

        var envelope = FsShownFileResult.TryRead(result).ShouldNotBeNull();
        (envelope.ShownToPerson, envelope.Visual, envelope.Note).ShouldBe((true, false, null));
        result.AsObject().ContainsKey("visual").ShouldBeFalse();
    }

    // A refusal never costs the transfer: the mount is asked the size first.
    [Fact]
    public async Task AFileOverTheCeiling_IsRefused_BeforeAnyByteIsPulled()
    {
        _size = VfsFileShowTool.MaxBytes + 1;

        var envelope = FsShownFileResult.TryRead(await Tool().RunAsync(ReportPath)).ShouldNotBeNull();

        envelope.ShownToPerson.ShouldBeFalse();
        envelope.Note.ShouldNotBeNull().ShouldContain("20 MB");
        _pulls.ShouldBe(0);
        _written.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEmptyFile_IsNotShown()
    {
        _size = 0;

        var envelope = FsShownFileResult.TryRead(await Tool().RunAsync(ReportPath)).ShouldNotBeNull();

        envelope.ShownToPerson.ShouldBeFalse();
        _pulls.ShouldBe(0);
    }

    [Fact]
    public async Task AHostThatKeepsNoShownFiles_SaysSo_AndPullsNothing()
    {
        var envelope = FsShownFileResult.TryRead(await new VfsFileShowTool(_registry.Object).RunAsync(ReportPath)).ShouldNotBeNull();

        envelope.ShownToPerson.ShouldBeFalse();
        envelope.Note.ShouldNotBeNullOrWhiteSpace();
        _pulls.ShouldBe(0);
    }

    // Told before any byte, where the turn's channel can put no file in front of anyone (a voice turn): the
    // model then says where the file is instead of believing it was shown.
    [Fact]
    public async Task AConversationWhoseChannelTakesNoFiles_IsToldSo_AndPullsNothing()
    {
        var arguments = new Microsoft.Extensions.AI.AIFunctionArguments
        {
            Context = new Dictionary<object, object?> { [PersonFiles.ContextKey] = new PersonFiles(_ => Task.FromResult(false)) }
        };

        var envelope = FsShownFileResult.TryRead(await Tool().RunAsync(ReportPath, arguments)).ShouldNotBeNull();

        envelope.ShownToPerson.ShouldBeFalse();
        envelope.Note.ShouldNotBeNull().ShouldContain("cannot show");
        _pulls.ShouldBe(0);
        _written.ShouldBeEmpty();
    }

    [Fact]
    public async Task APathNoMountHolds_IsAnsweredAsTheRegistryAnswersIt()
    {
        _registry.Setup(r => r.Resolve("/nowhere/x.txt"))
            .Returns(FsError.Fail<FileSystemResolution>(global::Domain.Tools.ToolError.Codes.NotFound, "no such mount"));

        var result = await Tool().RunAsync("/nowhere/x.txt");

        FsShownFileResult.TryRead(result).ShouldBeNull();
        result["ok"]!.GetValue<bool>().ShouldBeFalse();
    }

    private VfsFileShowTool Tool(VisualReading? reading = null) => new(_registry.Object, new ReadImageSupport
    {
        Visuals = reading is null ? null : Mock.Of<IVisualReader>(v => v.Read(It.IsAny<ReadOnlyMemory<byte>>()) == reading),
        Store = new RecordingStore(_written),
        CurrentCallId = () => "call-1",
        CurrentConversationId = () => "conv-1"
    });

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(
        string _, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        _pulls++;
        yield return new byte[] { 1, 2 };
        yield return new byte[] { 3, 4 };
    }

    private sealed class RecordingStore(List<(string ConversationId, string Key, ReadImage File)> written) : IReadImageStore
    {
        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            written.Add((conversationId, callId, image));
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult<ReadImage?>(null);

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct) => Task.CompletedTask;
    }
}