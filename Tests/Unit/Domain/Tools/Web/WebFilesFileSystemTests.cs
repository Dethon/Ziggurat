using System.Text;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Web.Vfs;
using Infrastructure.Clients;
using McpServerWebSearch.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Web;

// /web is where a file waits between the agent's mounts and the browser: a page's download lands
// there, a file to upload is copied there first. One conversation's files are no other's.
public sealed class WebFilesFileSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"web-files-{Guid.NewGuid():N}");
    private readonly WebFileAreas _areas;
    private readonly WebFilesFileSystem _mount;

    public WebFilesFileSystemTests()
    {
        _areas = new WebFileAreas(_root, maxAreaBytes: 1000);
        _mount = new WebFilesFileSystem(_areas, new LocalFileSystemClient());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task AConversationsFiles_AreItsOwn()
    {
        var mine = _mount.For(new FileSystemCaller(TestTurns.Of("mine"), null));
        var theirs = _mount.For(new FileSystemCaller(TestTurns.Of("theirs"), null));

        (await mine.WriteBlobAsync("cv.pdf", Base64("my cv"), 0, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsBlobWriteResult>.Ok>();

        Entries(await mine.GlobAsync("/", "*", CancellationToken.None)).ShouldBe(["cv.pdf"]);
        Entries(await theirs.GlobAsync("/", "*", CancellationToken.None)).ShouldBeEmpty();
        (await theirs.InfoAsync("cv.pdf", CancellationToken.None)).ShouldBeOfType<FsResult<FsInfoResult>.Ok>()
            .Value.Exists.ShouldBeFalse();
    }

    [Fact]
    public void ACallNamingNoConversation_IsRefused_NeverServedFromASharedPlace()
    {
        var refused = Should.Throw<FileSystemOperationException>(() => _mount.For(FileSystemCaller.Nobody));

        refused.Error.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
    }

    [Fact]
    public async Task WhatWouldNotFit_IsRefusedByName_AndWhatIsThereStays()
    {
        var mine = _mount.For(new FileSystemCaller(TestTurns.Of("mine"), null));
        await mine.WriteBlobAsync("a.bin", Convert.ToBase64String(new byte[600]), 0, false, true, CancellationToken.None);

        var over = await mine.WriteBlobAsync(
            "b.bin", Convert.ToBase64String(new byte[600]), 0, false, true, CancellationToken.None);

        over.ShouldBeOfType<FsResult<FsBlobWriteResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.QuotaExceeded);
        Entries(await mine.GlobAsync("/", "*", CancellationToken.None)).ShouldBe(["a.bin"]);
    }

    // Judged with what it replaces taken off, and a directory by all it holds.
    [Theory]
    [InlineData("one/x.bin", "two/x.bin", true)]
    [InlineData("one", "two", true)]
    [InlineData("one/x.bin", "two/y.bin", false)]
    [InlineData("one", "three", false)]
    public async Task ACopy_IsJudgedByWhatItAdds(string source, string destination, bool fits)
    {
        var mine = _mount.For(new FileSystemCaller(TestTurns.Of("mine"), null));
        await mine.WriteBlobAsync("one/x.bin", Convert.ToBase64String(new byte[400]), 0, false, true, CancellationToken.None);
        await mine.WriteBlobAsync("two/x.bin", Convert.ToBase64String(new byte[300]), 0, false, true, CancellationToken.None);

        var copied = await mine.CopyAsync(source, destination, overwrite: true, createDirectories: true, CancellationToken.None);

        (copied is FsResult<FsCopyResult>.Err { Error: var refused } ? refused.ErrorCode : null)
            .ShouldBe(fits ? null : ToolError.Codes.QuotaExceeded);
    }

    [Theory]
    [InlineData("/web/cv.pdf")]
    [InlineData("cv.pdf")]
    [InlineData("/cv.pdf")]
    public void AFileOfTheArea_IsFoundByTheNameItsMountGivesIt(string spelled)
    {
        var area = _areas.For("jonas:mine");
        File.WriteAllText(Path.Combine(area.Directory, "cv.pdf"), "x");

        area.Resolve(spelled).ShouldBe(Path.Combine(area.Directory, "cv.pdf"));
    }

    [Theory]
    [InlineData("/web/../other/cv.pdf")]
    [InlineData("../cv.pdf")]
    [InlineData("/etc/passwd")]
    [InlineData("/web/missing.pdf")]
    [InlineData("/web/")]
    [InlineData("/vault/cv.pdf")]
    public void WhatIsNotAFileOfTheArea_IsNotFound(string spelled)
    {
        var area = _areas.For("jonas:mine");
        File.WriteAllText(Path.Combine(area.Directory, "cv.pdf"), "x");

        area.Resolve(spelled).ShouldBeNull();
    }

    // The name is the page's to suggest, so it is a file's name and nothing else: no directory, no
    // leading dot, nothing a shell reads as more than a name.
    [Theory]
    [InlineData("orders.csv", "orders.csv")]
    [InlineData("../../etc/cron.d/job", "job")]
    [InlineData("..\\..\\boot.ini", "boot.ini")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("a b;rm -rf $HOME.txt", "a b_rm -rf _HOME.txt")]
    [InlineData("", "download")]
    [InlineData("...", "download")]
    public void ADownloadsName_IsMadeAFilesName(string suggested, string kept)
    {
        var area = _areas.For("jonas:mine");

        Path.GetFileName(area.PathFor(suggested)).ShouldBe(kept);
    }

    [Fact]
    public void ASecondDownloadOfAName_IsKeptBesideTheFirst()
    {
        var area = _areas.For("jonas:mine");
        File.WriteAllText(area.PathFor("orders.csv"), "first");

        Path.GetFileName(area.PathFor("orders.csv")).ShouldBe("orders-2.csv");
        area.Told(area.PathFor("orders.csv")).ShouldBe("/web/orders-2.csv");
    }

    // A staging place, not a store: what nobody has touched for the keep time goes, and the rest stays.
    [Fact]
    public void AnAreaNobodyTouchedForTheKeepTime_IsRemoved()
    {
        var old = _areas.For("jonas:old");
        var fresh = _areas.For("jonas:fresh");
        File.WriteAllText(Path.Combine(old.Directory, "a.txt"), "x");
        File.WriteAllText(Path.Combine(fresh.Directory, "b.txt"), "x");
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(Path.Combine(old.Directory, "a.txt"), now.AddHours(-30).UtcDateTime);
        Directory.SetLastWriteTimeUtc(old.Directory, now.AddHours(-30).UtcDateTime);

        _areas.Sweep(TimeSpan.FromHours(24), now).ShouldBe(1);

        Directory.Exists(old.Directory).ShouldBeFalse();
        File.Exists(Path.Combine(fresh.Directory, "b.txt")).ShouldBeTrue();
    }

    [Fact]
    public async Task WhatAStoppedServerLeft_IsSweptAsTheNextOneStarts()
    {
        var old = _areas.For("jonas:old");
        Directory.SetLastWriteTimeUtc(old.Directory, DateTime.UtcNow.AddHours(-30));
        using var sweep = new WebFileSweep(_areas, TimeSpan.FromHours(24), TimeProvider.System, NullLogger<WebFileSweep>.Instance);

        await sweep.StartAsync(CancellationToken.None);

        await Eventually.Until(() => !Directory.Exists(old.Directory), "the start sweeps what was left");
        await sweep.StopAsync(CancellationToken.None);
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static IReadOnlyList<string> Entries(FsResult<FsGlobResult> result) =>
        result.ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value.Entries;
}