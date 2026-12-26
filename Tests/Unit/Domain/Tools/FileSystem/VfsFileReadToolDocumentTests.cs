using System.Runtime.CompilerServices;
using System.Text;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// A PDF read is sent whole, as it is: the file is pulled, checked to be a PDF and counted, then stored
// for the send under the call, its envelope naming its pages. A model that does not read documents is
// told so before any byte, and pointed at the sandbox, where its text can be pulled out.
public class VfsFileReadToolDocumentTests
{
    private const string ScanPath = "/sandbox/uploads/scan.pdf";
    private const string ScanRelative = "uploads/scan.pdf";

    private static readonly byte[] _pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj << >> endobj\n%%EOF\n");

    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly Mock<IFileSystemBackend> _backend = new();
    private readonly List<(string CallId, ReadImage Image)> _written = [];
    private readonly FakeReader _reader = new();
    private byte[] _file = _pdf;
    private long? _stated;
    private int _pulls;

    public VfsFileReadToolDocumentTests()
    {
        _registry.Setup(r => r.Resolve(ScanPath))
            .Returns(new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(_backend.Object, ScanRelative)));
        _backend.Setup(b => b.InfoAsync(ScanRelative, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FsResult<FsInfoResult>.Ok(
                new FsInfoResult { Exists = true, Path = ScanRelative, Size = _stated ?? _file.Length }));
        _backend.Setup(b => b.ReadChunksAsync(ScanRelative, It.IsAny<CancellationToken>()))
            .Returns(Chunks);
    }

    [Fact]
    public async Task APdf_AnswersItsPages_AndStoresTheFileAsItIs()
    {
        var result = await Tool().RunAsync(ScanPath);

        var envelope = FsDocumentReadResult.TryRead(result).ShouldNotBeNull();
        envelope.Shown.ShouldBeTrue();
        envelope.MediaType.ShouldBe("application/pdf");
        envelope.Pages.ShouldBe(7);
        envelope.SizeBytes.ShouldBe(_pdf.Length);
        envelope.Note.ShouldBeNull();
        _reader.Read.ShouldBe(_pdf);
        _written.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            w => w.CallId.ShouldBe("call-1"),
            w => w.Image.MediaType.ShouldBe("application/pdf"),
            w => w.Image.Bytes.ShouldBe(_pdf),
            w => w.Image.VirtualPath.ShouldBe(ScanPath));
        // No other read's envelope recognises a document read.
        FsImageReadResult.TryRead(result).ShouldBeNull();
        FsVideoReadResult.TryRead(result).ShouldBeNull();
        FsAudioReadResult.TryRead(result).ShouldBeNull();
    }

    [Fact]
    public async Task AWindow_IsIgnoredAndSaidSo()
    {
        var envelope = FsDocumentReadResult.TryRead(await Tool().RunAsync(ScanPath, offset: 3, limit: 2))!;

        envelope.Shown.ShouldBeTrue();
        envelope.Note!.ShouldContain("offset and limit do not apply to a PDF");
    }

    [Fact]
    public async Task AModelThatDoesNotReadDocuments_IsToldSo_AndPointedAtTheSandbox_BeforeAnyByte()
    {
        var envelope = FsDocumentReadResult.TryRead(await Tool(reads: false).RunAsync(ScanPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("does not read documents");
        envelope.Note!.ShouldContain("sandbox");
        _pulls.ShouldBe(0);
    }

    [Fact]
    public async Task AHostWithNoDocumentReader_SaysItCannotShowPdfs()
    {
        var tool = new VfsFileReadTool(_registry.Object, Support() with { Documents = null });

        var envelope = FsDocumentReadResult.TryRead(await tool.RunAsync(ScanPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("cannot show PDFs");
        _pulls.ShouldBe(0);
    }

    [Fact]
    public async Task APdfOverTheSizeCeiling_IsRefusedBeforeAnyByte()
    {
        _stated = 5_000;

        var envelope = FsDocumentReadResult.TryRead(await Tool().RunAsync(ScanPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.SizeBytes.ShouldBe(5_000);
        envelope.Note!.ShouldContain("over this host's 1000-byte limit");
        _pulls.ShouldBe(0);
    }

    // A file only named .pdf would fail every request it is sent in, for as long as it stays in view.
    [Fact]
    public async Task AFileThatIsNoPdf_IsRefused_BeforeTheReaderOrTheStore()
    {
        _file = Encoding.ASCII.GetBytes("<html>not a pdf</html>");

        var envelope = FsDocumentReadResult.TryRead(await Tool().RunAsync(ScanPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("is not a PDF");
        _reader.Read.ShouldBeNull();
        _written.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheReadersRefusal_IsSaid_NamingThePages()
    {
        _reader.Answer = new DocumentReading.Refused("The PDF has 300 pages, over this host's limit of 100.", 300);

        var envelope = FsDocumentReadResult.TryRead(await Tool().RunAsync(ScanPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Pages.ShouldBe(300);
        envelope.Note!.ShouldContain("300 pages");
        _written.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEmptyFile_IsRefused()
    {
        _file = [];

        var envelope = FsDocumentReadResult.TryRead(await Tool().RunAsync(ScanPath))!;

        envelope.Shown.ShouldBeFalse();
        envelope.Note!.ShouldContain("empty");
        _written.ShouldBeEmpty();
    }

    // A mount with no bytes behind it (timers, schedules) answers that it cannot be read as what it is.
    [Fact]
    public async Task AMountWithNoBytes_SaysThePdfCannotBeReadAsOne()
    {
        _backend.Setup(b => b.ReadChunksAsync(ScanRelative, It.IsAny<CancellationToken>()))
            .Throws(new NotSupportedException("this mount renders its files"));

        var result = (await Tool().RunAsync(ScanPath)).ToJsonString();

        result.ShouldContain("cannot be read as a PDF");
        result.ShouldNotContain("image");
    }

    [Theory]
    [InlineData("/a.pdf", "application/pdf")]
    [InlineData("/A.PDF", "application/pdf")]
    [InlineData("/a.docx", null)]
    [InlineData("/a.pdf.txt", null)]
    public void OnlyAPdf_IsADocument(string path, string? mediaType) =>
        DocumentFileKinds.MediaTypeFor(path).ShouldBe(mediaType);

    private VfsFileReadTool Tool(bool reads = true) =>
        new(_registry.Object, Support() with { Inputs = () => ModelInputs.Everything() with { Documents = reads } });

    private ReadImageSupport Support() => new()
    {
        Store = new RecordingStore(_written),
        Documents = _reader,
        CurrentCallId = () => "call-1",
        CurrentConversationId = () => "conv-1"
    };

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(
        string _, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        _pulls++;
        yield return _file;
    }

    private sealed class FakeReader : IDocumentReader
    {
        public byte[]? Read { get; private set; }

        public DocumentReading Answer { get; set; } = new DocumentReading.Counted(7);

        public long MaxSourceBytes => 1_000;

        public Task<DocumentReading> ReadAsync(ReadOnlyMemory<byte> pdf, CancellationToken ct)
        {
            Read = pdf.ToArray();
            return Task.FromResult(Answer);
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