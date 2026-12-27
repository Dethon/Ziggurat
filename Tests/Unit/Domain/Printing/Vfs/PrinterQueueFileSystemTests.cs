using System.Text;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Domain.Tools.Printing;
using Domain.Tools.Printing.Vfs;
using Infrastructure.Printing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Tests.Unit.Domain.Printing.Vfs;

public class PrinterQueueFileSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "printfs-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakePrinterClient _printer = new();
    private PrintSpool _spool = null!;
    private PrintQueueCoordinator _coordinator = null!;
    private readonly PrintQueueGate _gate = new();

    private PrinterQueueFileSystem Build(TimeSpan? regexMatchTimeout = null, PrintSpool? spool = null)
    {
        _spool = spool ?? new PrintSpool(_root, _clock);
        _coordinator = new PrintQueueCoordinator(_spool, _printer, _gate, _clock,
            TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
        return new PrinterQueueFileSystem(
            _spool, _printer, _gate, "text,jpeg,pwg-raster,urf,pcl", new ArrivingFiles(_root, _clock), regexMatchTimeout, _clock);
    }

    // status.json's submittedAt is read beside a turn prefix that speaks local time; a UTC stamp
    // there is read as local and mis-ages the job, so it is said in the operating zone like a timer.
    [Fact]
    public async Task StatusJson_SaysSubmittedAt_InTheOperatingZone()
    {
        _clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"));
        var fs = Build();
        await fs.CreateAsync("note.txt", "print me", false, true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _coordinator.SubmitDueAsync(CancellationToken.None);

        var status = (await fs.ReadAsync("status.json", null, null, CancellationToken.None)).ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;

        status.Content.ShouldContain("2026-06-01T14:00:01+02:00");
        status.Content.ShouldNotContain("Z\"");
    }

    [Fact]
    public async Task StatusJson_IsReadOnly()
    {
        var fs = Build();

        var create = await fs.CreateAsync("status.json", "{}", true, true, CancellationToken.None);
        create.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.ErrorCode.ShouldBe("unsupported_operation");

        var delete = await fs.DeleteAsync("status.json", CancellationToken.None);
        delete.ShouldBeOfType<FsResult<FsRemoveResult>.Err>().Error.ErrorCode.ShouldBe("unsupported_operation");

        var edit = await fs.EditAsync("status.json", new[] { new TextEdit("a", "b") }, CancellationToken.None);
        edit.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error.ErrorCode.ShouldBe("unsupported_operation");
    }

    [Fact]
    public async Task Create_QueuesText_Glob_Read_And_StatusReflectIt()
    {
        var fs = Build();

        var create = await fs.CreateAsync("note.txt", "print me", false, true, CancellationToken.None);
        create.ShouldBeOfType<FsResult<FsCreateResult>.Ok>().Value.Status.ShouldBe("queued");

        var glob = (await fs.GlobAsync("/", "*", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;
        glob.Entries.ShouldContain("/note.txt");
        glob.Entries.ShouldContain("/status.json");

        var read = (await fs.ReadAsync("note.txt", null, null, CancellationToken.None)).ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;
        read.Content.ShouldBe("print me");

        var status = (await fs.ReadAsync("status.json", null, null, CancellationToken.None)).ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;
        status.Content.ShouldContain("note.txt");
        status.Content.ShouldContain("Queued");
    }

    // basePath scopes the pattern on every other mount, and the glob tool advertises that to the
    // model. The print queue is flat, so a basePath below the root matches nothing at all.
    [Fact]
    public async Task Glob_BasePathBelowTheRoot_ScopesThePatternAndMatchesNothing()
    {
        var fs = Build();
        await fs.CreateAsync("report.txt", "hello", false, true, CancellationToken.None);

        var glob = (await fs.GlobAsync("/subdir", "*", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldBeEmpty();
    }

    // A trailing slash asks for directories only. The print queue has none, so the answer is empty
    // rather than the file list the pattern would otherwise produce.
    [Fact]
    public async Task Glob_TrailingSlash_ReturnsDirectoriesOnly()
    {
        var fs = Build();
        await fs.CreateAsync("report.txt", "hello", false, true, CancellationToken.None);

        var glob = (await fs.GlobAsync("/", "*/", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Create_DuplicateName_RequiresOverwrite()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "v1", false, true, CancellationToken.None);

        var dup = await fs.CreateAsync("note.txt", "v2", false, true, CancellationToken.None);
        dup.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.ErrorCode.ShouldBe("already_exists");

        var ok = await fs.CreateAsync("note.txt", "v2", true, true, CancellationToken.None);
        ok.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        (await fs.ReadAsync("note.txt", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldBe("v2");
    }

    [Fact]
    public async Task Delete_BeforeSubmit_DoesNotPrint()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "print me", false, true, CancellationToken.None);

        var delete = await fs.DeleteAsync("note.txt", CancellationToken.None);
        delete.ShouldBeOfType<FsResult<FsRemoveResult>.Ok>();

        _printer.Submissions.ShouldBeEmpty();
        _printer.Canceled.ShouldBeEmpty();
        (await fs.GlobAsync("/", "*", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>()
            .Value.Entries.ShouldNotContain("/note.txt");
    }

    [Fact]
    public async Task ReadAndInfo_BinaryDocument_AreHandled()
    {
        var fs = Build();
        // A supported binary format (JPEG) — read-as-text still fails, info still works.
        await WriteAsync(fs, "scan.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10], overwrite: true);

        var read = await fs.ReadAsync("scan.jpg", null, null, CancellationToken.None);
        read.ShouldBeOfType<FsResult<FsReadResult>.Err>().Error.ErrorCode.ShouldBe("unsupported_operation");

        var info = (await fs.InfoAsync("scan.jpg", CancellationToken.None)).ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;
        info.Exists.ShouldBeTrue();
        info.Size.ShouldBe(6);
    }

    [Fact]
    public async Task WriteBlob_UnsupportedFormat_IsRejected()
    {
        var fs = Build();
        // PDF is not in the supported set; the backend rejects it rather than spooling unprintable bytes.
        (await WriteAsync(fs, "scan.pdf", [0x25, 0x50, 0x44, 0x46, 0x00, 0x01], overwrite: true))
            .ShouldBeOfType<FsResult<FsBlobWriteResult>.Err>().Error.ErrorCode.ShouldBe("unsupported_operation");
        (await _spool.ListAsync(CancellationToken.None)).ShouldBeEmpty();
    }

    // Copying a file over a queued document arrives as ranged writes: the old job is the printer's by
    // then, and left running both would print.
    [Fact]
    public async Task WriteBlob_OverASubmittedDocument_CancelsItsJob()
    {
        var fs = Build();
        var jobId = await SubmittedAsync(fs, "note.txt", "old");

        (await WriteAsync(fs, "note.txt", "new", overwrite: true)).ShouldBeOfType<FsResult<FsBlobWriteResult>.Ok>();

        _printer.Canceled.ShouldBe([jobId]);
        (await _spool.GetAsync("note.txt", CancellationToken.None))!.IsSubmitted.ShouldBeFalse();
    }

    // The writes went quiet for longer than the debounce in the middle of one document, so its first
    // half was submitted: what prints is the whole of it.
    [Fact]
    public async Task WriteBlob_OfTheRestOfADocumentAlreadySubmitted_PrintsItWhole()
    {
        var fs = Build();
        var jobId = await SubmittedAsync(fs, "note.txt", "first half, ");

        await WriteAsync(fs, "note.txt", "second half", overwrite: false, offset: 12);
        _clock.Advance(TimeSpan.FromMilliseconds(600));
        await _coordinator.SubmitDueAsync(CancellationToken.None);

        _printer.Canceled.ShouldBe([jobId]);
        Encoding.UTF8.GetString(_printer.Submissions[^1].Document).ShouldBe("first half, second half");
    }

    // Either is whole and has its own job: the old one until nothing can stop the new one any more, and from then on that.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADocumentCutOffAsItTakesAnothersPlace_LeavesOneOfTheTwoToPrint(bool beforeTheOldOneIsCancelled)
    {
        using var cut = new CancellationTokenSource();
        var asked = new AskedClock();
        var fs = Build(spool: new PrintSpool(_root, asked));
        await fs.CreateAsync("note.txt", "old", overwrite: true, true, CancellationToken.None);
        await _spool.MarkSubmittedAsync("note.txt", 7, _clock.GetUtcNow(), CancellationToken.None);
        if (beforeTheOldOneIsCancelled)
        {
            asked.Asked = cut.Cancel;
        }
        else
        {
            _printer.Cancelling = cut.Cancel;
        }

        var sent = fs.WriteBlobAsync(
            new BlobPart("note.txt", Convert.ToBase64String("new"u8), Overwrite: true) { Transfer = "one", Last = true }, cut.Token);

        await Task.WhenAny(sent);
        cut.IsCancellationRequested.ShouldBeTrue();
        sent.IsCanceled.ShouldBe(beforeTheOldOneIsCancelled);
        _printer.Canceled.ShouldBe(beforeTheOldOneIsCancelled ? [] : [7]);
        (await _spool.ReadAllBytesAsync("note.txt", CancellationToken.None)).ShouldBe(beforeTheOldOneIsCancelled ? "old"u8.ToArray() : "new"u8.ToArray());
        (await _spool.GetAsync("note.txt", CancellationToken.None))!.JobId.ShouldBe(beforeTheOldOneIsCancelled ? 7 : null);
        Directory.GetFiles(_root).Length.ShouldBe(2);
    }

    // The printer has given the old one up by then, so the new one is all there is to print.
    [Theory]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("copy")]
    [InlineData("an older agent's part")]
    [InlineData("remove")]
    public async Task AWriteCutOffAsTheOldJobIsCancelled_GoesOnToItsEnd(string way)
    {
        using var cut = new CancellationTokenSource();
        var fs = Build();
        await fs.CreateAsync("other.txt", "new", overwrite: true, true, CancellationToken.None);
        await fs.CreateAsync("note.txt", "old", overwrite: true, true, CancellationToken.None);
        await _spool.MarkSubmittedAsync("note.txt", 7, _clock.GetUtcNow(), CancellationToken.None);
        _printer.Cancelling = cut.Cancel;

        await (way switch
        {
            "create" => (Task)fs.CreateAsync("note.txt", "new", overwrite: true, true, cut.Token),
            "edit" => fs.EditAsync("note.txt", [new TextEdit("old", "new")], cut.Token),
            "copy" => fs.CopyAsync("other.txt", "note.txt", overwrite: true, true, cut.Token),
            "remove" => fs.DeleteAsync("note.txt", cut.Token),
            _ => fs.WriteBlobAsync(new BlobPart("note.txt", Convert.ToBase64String("new"u8), Overwrite: true), cut.Token)
        });

        cut.IsCancellationRequested.ShouldBeTrue();
        (await _spool.ReadAllBytesAsync("note.txt", CancellationToken.None)).ShouldBe(way == "remove" ? null : "new"u8.ToArray());
        (await _spool.GetAsync("note.txt", CancellationToken.None))?.JobId.ShouldBeNull();
    }

    private sealed class AskedClock : FakeTimeProvider
    {
        public Action? Asked { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            Asked?.Invoke();
            return base.GetUtcNow();
        }
    }

    // However long its parts are apart, it prints once and whole; the one it replaces goes on printing until then.
    [Fact]
    public async Task ADocumentCopiedIn_IsQueuedOnceAllOfItHasCome()
    {
        var fs = Build();
        var jobId = await SubmittedAsync(fs, "note.txt", "the old one");

        await fs.Held().WriteChunksAsync("note.txt", slowly(), overwrite: true, createDirectories: true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _coordinator.TickAsync(CancellationToken.None);

        _printer.Canceled.ShouldBe([jobId]);
        _printer.Submissions.Select(job => Encoding.UTF8.GetString(job.Document)).ShouldBe(["the old one", "one, two, three"]);

        async IAsyncEnumerable<ReadOnlyMemory<byte>> slowly()
        {
            foreach (var part in new[] { "one, ", "two, ", "three" })
            {
                yield return Encoding.UTF8.GetBytes(part);
                _clock.Advance(TimeSpan.FromSeconds(1));
                await _coordinator.TickAsync(CancellationToken.None);
                _printer.Canceled.ShouldBeEmpty();
            }
        }
    }

    // Taken off the queue, or printed and gone, while the rest of it was still being copied in: a later part
    // written on its own is a document of zeros up to where it starts, and it would print.
    [Fact]
    public async Task WriteBlob_OfTheRestOfADocumentNoLongerQueued_IsRefused()
    {
        var fs = Build();
        await WriteAsync(fs, "note.txt", "first half, ", overwrite: true);
        await fs.DeleteAsync("note.txt", CancellationToken.None);

        (await WriteAsync(fs, "note.txt", "second half", overwrite: true, offset: 12))
            .ShouldBeOfType<FsResult<FsBlobWriteResult>.Err>().Error.ErrorCode.ShouldBe("invalid_argument");

        (await _spool.ListAsync(CancellationToken.None)).ShouldBeEmpty();
    }

    // Another document put in its place while it was being copied in: the two are not mixed.
    [Fact]
    public async Task WriteBlob_OfTheRestOfADocumentReplacedMeanwhile_IsRefused()
    {
        var fs = Build();
        await WriteAsync(fs, "note.txt", "first half, ", overwrite: true);
        await fs.CreateAsync("note.txt", "another", overwrite: true, true, CancellationToken.None);

        (await WriteAsync(fs, "note.txt", "second half", overwrite: true, offset: 12))
            .ShouldBeOfType<FsResult<FsBlobWriteResult>.Err>().Error.ErrorCode.ShouldBe("invalid_argument");

        Encoding.UTF8.GetString((await _spool.ReadAllBytesAsync("note.txt", CancellationToken.None))!).ShouldBe("another");
    }

    [Fact]
    public async Task WriteBlob_OverAQueuedDocument_RequiresOverwrite()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "old", false, true, CancellationToken.None);

        (await WriteAsync(fs, "note.txt", "new", overwrite: false))
            .ShouldBeOfType<FsResult<FsBlobWriteResult>.Err>().Error.ErrorCode.ShouldBe("already_exists");

        (await fs.ReadAsync("note.txt", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldBe("old");
    }

    [Fact]
    public async Task WriteBlob_WaitsForSharedGate()
    {
        var fs = Build();
        using var held = await _gate.AcquireAsync(CancellationToken.None);

        var write = WriteAsync(fs, "note.txt", "new", overwrite: true);
        await Eventually.Settle();

        write.IsCompleted.ShouldBeFalse();
        held.Dispose();
        (await write).ShouldBeOfType<FsResult<FsBlobWriteResult>.Ok>();
    }

    // Answered as empty and finished, a copy of a document that is not there made an empty file and said ok.
    [Fact]
    public async Task ReadBlob_OfADocumentThatIsNotQueued_IsNotFound()
    {
        var fs = Build();

        (await fs.ReadBlobAsync("gone.txt", 0, 1024, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsBlobReadResult>.Err>().Error.ErrorCode.ShouldBe("not_found");
    }

    // A command in the sandbox reads a mount's bytes.
    [Fact]
    public async Task ReadBlob_OfStatusJson_IsTheTextItReadsAs()
    {
        var fs = Build();
        await SubmittedAsync(fs, "note.txt", "print me");
        var text = (await fs.ReadAsync("status.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;

        var bytes = (await fs.ReadBlobAsync("status.json", 0, 256 * 1024, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsBlobReadResult>.Ok>().Value;

        Encoding.UTF8.GetString(Convert.FromBase64String(bytes.ContentBase64)).ShouldBe(text);
        bytes.Eof.ShouldBeTrue();
    }

    private static Task<FsResult<FsBlobWriteResult>> WriteAsync(
        PrinterQueueFileSystem fs, string name, string text, bool overwrite, long offset = 0) =>
        WriteAsync(fs, name, Encoding.UTF8.GetBytes(text), overwrite, offset);

    private static Task<FsResult<FsBlobWriteResult>> WriteAsync(
        PrinterQueueFileSystem fs, string name, byte[] bytes, bool overwrite, long offset = 0) =>
        fs.WriteBlobAsync(new BlobPart(name, Convert.ToBase64String(bytes), offset, overwrite), CancellationToken.None);

    private async Task<int> SubmittedAsync(PrinterQueueFileSystem fs, string name, string text)
    {
        await fs.CreateAsync(name, text, false, true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(600));
        await _coordinator.SubmitDueAsync(CancellationToken.None);
        return (await _spool.GetAsync(name, CancellationToken.None))!.JobId!.Value;
    }

    [Fact]
    public async Task Edit_ReplacesText_AndCancelsPriorSubmission()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "hello world", false, true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(600));
        await _coordinator.SubmitDueAsync(CancellationToken.None);
        var jobId = (await _spool.GetAsync("note.txt", CancellationToken.None))!.JobId!.Value;

        var edit = await fs.EditAsync("note.txt", new[] { new TextEdit("world", "there") }, CancellationToken.None);
        edit.ShouldBeOfType<FsResult<FsEditResult>.Ok>().Value.TotalOccurrencesReplaced.ShouldBe(1);

        _printer.Canceled.ShouldContain(jobId);
        (await fs.ReadAsync("note.txt", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldBe("hello there");
        (await _spool.GetAsync("note.txt", CancellationToken.None))!.IsSubmitted.ShouldBeFalse();
    }

    [Fact]
    public async Task Edit_OfATextAlmostThere_ShowsTheDocumentsOwn()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "milk\nbrown bread", false, true, CancellationToken.None);

        var edit = await fs.EditAsync("note.txt", [new TextEdit("brown  bread", "rye")], CancellationToken.None);

        edit.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error.Hint.ShouldBe("The closest text is at line 2:\nbrown bread");
    }

    [Fact]
    public async Task Copy_DuplicatesDocumentAsNewQueueEntry()
    {
        var fs = Build();
        await fs.CreateAsync("a.txt", "content", false, true, CancellationToken.None);

        var copy = await fs.CopyAsync("a.txt", "b.txt", false, true, CancellationToken.None);
        copy.ShouldBeOfType<FsResult<FsCopyResult>.Ok>();

        (await fs.ReadAsync("b.txt", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldBe("content");
    }

    [Fact]
    public async Task Search_FindsTextAcrossQueuedDocuments()
    {
        var fs = Build();
        await fs.CreateAsync("a.txt", "the quick brown fox", false, true, CancellationToken.None);
        await fs.CreateAsync("b.txt", "lazy dog", false, true, CancellationToken.None);

        var search = (await fs.SearchAsync("quick", false, null, null, "*", 50, 0, VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        search.FilesWithMatches.ShouldBe(1);
        search.Results[0].File.ShouldBe("/a.txt");
    }

    [Theory]
    [InlineData("a.txt", null, new[] { "/a.txt" })]
    [InlineData("/a.txt", null, new[] { "/a.txt" })]
    [InlineData(null, "/", new[] { "/a.txt", "/b.txt" })]
    [InlineData(null, "elsewhere", new string[0])]
    public async Task Search_ReadsOnlyWhatItsPathNames(string? path, string? directoryPath, string[] found)
    {
        var fs = Build();
        await fs.CreateAsync("a.txt", "the quick brown fox", false, true, CancellationToken.None);
        await fs.CreateAsync("b.txt", "a quick dog", false, true, CancellationToken.None);

        (await fs.SearchAsync("quick", false, path, directoryPath, null, 50, 0, VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value.Results.Select(r => r.File).ShouldBe(found, ignoreOrder: true);
    }

    // filePattern is the second caller-supplied pattern in a search, and it was compiled with no
    // match timeout at all — on this mount the names it runs against are the caller's own file
    // names, so `*a*a*a…b` over a long one backtracks past any deadline and stalls the turn. It
    // answers the same timeout envelope the query already does.
    [Fact]
    public async Task Search_PathologicalFilePattern_ReturnsTimeoutEnvelope()
    {
        var fs = Build(TimeSpan.FromMilliseconds(1));
        await fs.CreateAsync(new string('a', 30) + ".txt", "content", false, true, CancellationToken.None);

        var search = await fs.SearchAsync(
            "content", false, null, null, string.Concat(Enumerable.Repeat("*a", 12)) + "b",
            50, 0, VfsTextSearchOutputMode.Content, CancellationToken.None);

        search.ShouldBeOfType<FsResult<FsSearchResult>.Err>().Error.ErrorCode.ShouldBe("timeout");
    }

    [Fact]
    public async Task Reads_DoNotPruneFinishedJobs_OnlyTheCoordinatorDoes()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "print me", false, true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(600));
        await _coordinator.SubmitDueAsync(CancellationToken.None);
        var jobId = (await _spool.GetAsync("note.txt", CancellationToken.None))!.JobId!.Value;

        _printer.CompleteJob(jobId);

        // Record the absence and let the grace window elapse so the job is now prune-eligible.
        await _coordinator.ReconcileAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(600));

        // Reads are side-effect free: globbing/reading/info must NOT prune the finished job.
        (await fs.GlobAsync("/", "*", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>()
            .Value.Entries.ShouldContain("/note.txt");
        await fs.ReadAsync("status.json", null, null, CancellationToken.None);
        await fs.InfoAsync("note.txt", CancellationToken.None);
        (await _spool.GetAsync("note.txt", CancellationToken.None)).ShouldNotBeNull();

        // The background coordinator reconcile is what actually prunes it.
        await _coordinator.ReconcileAsync(CancellationToken.None);
        (await _spool.GetAsync("note.txt", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Tick_WaitsForSharedGate_BeforeSubmitting()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "print me", false, true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(600)); // now past the submit debounce

        var holder = await _gate.AcquireAsync(CancellationToken.None);
        var tick = _coordinator.TickAsync(CancellationToken.None);
        await Task.Delay(100);
        tick.IsCompleted.ShouldBeFalse();      // blocked on the shared gate
        _printer.Submissions.ShouldBeEmpty();   // nothing submitted while a foreground op holds the gate

        holder.Dispose();
        await tick;
        _printer.Submissions.ShouldContain(s => s.JobName == "note.txt"); // proceeds once released
    }

    [Fact]
    public async Task Delete_WaitsForSharedGate()
    {
        var fs = Build();
        await fs.CreateAsync("note.txt", "print me", false, true, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(600));
        await _coordinator.SubmitDueAsync(CancellationToken.None);
        var jobId = (await _spool.GetAsync("note.txt", CancellationToken.None))!.JobId!.Value;

        var holder = await _gate.AcquireAsync(CancellationToken.None);
        var delete = fs.DeleteAsync("note.txt", CancellationToken.None);
        await Task.Delay(100);
        delete.IsCompleted.ShouldBeFalse();    // blocked on the shared gate
        _printer.Canceled.ShouldBeEmpty();      // no cancellation while the gate is held

        holder.Dispose();
        (await delete).ShouldBeOfType<FsResult<FsRemoveResult>.Ok>();
        _printer.Canceled.ShouldContain(jobId); // cancels once it can take the gate
    }
    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}