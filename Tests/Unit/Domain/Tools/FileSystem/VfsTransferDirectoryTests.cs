using System.Text;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

public class VfsTransferDirectoryTests
{
    [Fact]
    public async Task CopyAsync_CrossFsCopy_RecordsPerEntryResults()
    {
        var src = new Mock<IFileSystemBackend>().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["src/a.md", "src/sub/b.md"], Truncated = false, Total = 2
            }));
        src.Setup(b => b.ReadChunksAsync("src/a.md", It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("A")));
        src.Setup(b => b.ReadChunksAsync("src/sub/b.md", It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("BB")));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);

        var srcRes = new FileSystemResolution(src.Object, "src", "/vault");
        var dstRes = new FileSystemResolution(dst.Object, "dst", "/sandbox");

        var result = await TransferToolDriver.CopyAsync(
            srcRes, dstRes, "/vault/src", "/sandbox/dst",
            overwrite: false, createDirectories: true, ct: CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("ok");
        // One shape for both branches: a directory transfer names its two ends the way a file
        // transfer does, so either response reads the same way.
        result["source"]!.GetValue<string>().ShouldBe("/vault/src");
        result["destination"]!.GetValue<string>().ShouldBe("/sandbox/dst");
        result["summary"]!["transferred"]!.GetValue<int>().ShouldBe(2);
        result["summary"]!["failed"]!.GetValue<int>().ShouldBe(0);
        result["entries"]!.AsArray().Count.ShouldBe(2);
        // The caller never named these entries; the glob did. Each one carries its mount point so
        // the model can retry a failed entry without reconstructing its path.
        result["entries"]!.AsArray().Select(e => e!["source"]!.GetValue<string>())
            .ShouldBe(["/vault/src/a.md", "/vault/src/sub/b.md"], ignoreOrder: true);
        result["entries"]!.AsArray().Select(e => e!["destination"]!.GetValue<string>())
            .ShouldBe(["/sandbox/dst/a.md", "/sandbox/dst/sub/b.md"], ignoreOrder: true);
        dst.Verify(b => b.WriteChunksAsync("dst/a.md",
            It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
            false, true, It.IsAny<CancellationToken>()), Times.Once);
        dst.Verify(b => b.WriteChunksAsync("dst/sub/b.md",
            It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
            false, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CopyAsync_GlobEntryNotUnderSourceDir_RecordsFailedAndDoesNotWrite()
    {
        var src = new Mock<IFileSystemBackend>().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["src/a.md", "elsewhere/secret.md"], Truncated = false, Total = 2
            }));
        src.Setup(b => b.ReadChunksAsync("src/a.md", It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("A")));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);

        var srcRes = new FileSystemResolution(src.Object, "src", "/vault");
        var dstRes = new FileSystemResolution(dst.Object, "dst", "/sandbox");

        var result = await TransferToolDriver.CopyAsync(
            srcRes, dstRes, "/vault/src", "/sandbox/dst",
            overwrite: false, createDirectories: true, ct: CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("partial");
        result["summary"]!["transferred"]!.GetValue<int>().ShouldBe(1);
        result["summary"]!["failed"]!.GetValue<int>().ShouldBe(1);

        // An entry outside the requested source directory is outside the coordinate frame, so there
        // is no virtual path to report: the raw string goes in the message, where it reads as
        // diagnostics rather than as a path to retry. The directory it was measured against is
        // named the way the caller named it.
        var failedEntry = result["entries"]!.AsArray()
            .Single(e => e!["status"]!.GetValue<string>() == "failed")!;
        failedEntry["source"].ShouldBeNull();
        failedEntry["error"]!.GetValue<string>().ShouldContain("not under source directory '/vault/src'");
        failedEntry["error"]!.GetValue<string>().ShouldContain("elsewhere/secret.md");
        failedEntry["destination"].ShouldBeNull();

        dst.Verify(b => b.WriteChunksAsync(
                It.Is<string>(p => p.Contains("secret")),
                It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // A finished download's status.json is rendered when it is read and has no bytes to stream: read as a file that
    // failed, it left every move of a download off the mount half done, the source never removed.
    [Fact]
    public async Task MoveAsync_CrossFsWithARenderedEntry_LeavesItBehind_AndCompletes()
    {
        var src = new Mock<IFileSystemBackend>().HoldingDirectory("downloads/42");
        src.Setup(b => b.GlobAsync("downloads/42", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["downloads/42/film.mkv", "downloads/42/status.json"], Truncated = false, Total = 2,
                Rendered = ["downloads/42/status.json"]
            }));
        src.Setup(b => b.ReadChunksAsync("downloads/42/film.mkv", It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("film")));
        src.Setup(b => b.MoveOutCheckAsync("downloads/42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(FsMoveOutCheckResult.Allow("downloads/42"));
        src.Setup(b => b.DeleteAsync("downloads/42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsRemoveResult>.Ok(new FsRemoveResult { Status = "ok", Message = "", OriginalPath = "downloads/42", TrashPath = "" }));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4L);

        var result = await TransferToolDriver.MoveAsync(
            new FileSystemResolution(src.Object, "downloads/42", "/media"), new FileSystemResolution(dst.Object, "film", "/sandbox"),
            "/media/downloads/42", "/sandbox/film", overwrite: false, createDirectories: true, ct: CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("ok");
        result["summary"]!["transferred"]!.GetValue<int>().ShouldBe(1);
        result["summary"]!["skipped"]!.GetValue<int>().ShouldBe(1);
        src.Verify(b => b.DeleteAsync("downloads/42", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MoveAsync_CrossFsMoveAllSucceed_DeletesSourceRootNotPerFile()
    {
        var src = new Mock<IFileSystemBackend>().AllowingMoveOut().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["src/a.md", "src/sub/b.md"], Truncated = false, Total = 2
            }));
        src.Setup(b => b.ReadChunksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("X")));
        src.Setup(b => b.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
            {
                Status = "trashed", Message = "", OriginalPath = "src", TrashPath = ".trash/src"
            }));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);

        var srcRes = new FileSystemResolution(src.Object, "src", "/vault");
        var dstRes = new FileSystemResolution(dst.Object, "dst", "/sandbox");

        await TransferToolDriver.MoveAsync(
            srcRes, dstRes, "/vault/src", "/sandbox/dst",
            overwrite: false, createDirectories: true, ct: CancellationToken.None);

        src.Verify(b => b.DeleteAsync("src", It.IsAny<CancellationToken>()), Times.Once);
        src.Verify(b => b.DeleteAsync("src/a.md", It.IsAny<CancellationToken>()), Times.Never);
        src.Verify(b => b.DeleteAsync("src/sub/b.md", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MoveAsync_CrossFsMovePartialFailure_DoesNotDeleteAnySource()
    {
        var src = new Mock<IFileSystemBackend>().AllowingMoveOut().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["src/a.md", "src/b.md"], Truncated = false, Total = 2
            }));
        src.Setup(b => b.ReadChunksAsync("src/a.md", It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("A")));
        src.Setup(b => b.ReadChunksAsync("src/b.md", It.IsAny<CancellationToken>()))
            .Throws(new IOException("boom"));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);

        var srcRes = new FileSystemResolution(src.Object, "src", "/vault");
        var dstRes = new FileSystemResolution(dst.Object, "dst", "/sandbox");

        var result = await TransferToolDriver.MoveAsync(
            srcRes, dstRes, "/vault/src", "/sandbox/dst",
            overwrite: false, createDirectories: true, ct: CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("partial");
        src.Verify(b => b.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MoveAsync_TruncatedGlob_FailsWithoutSilentDrop()
    {
        // A capped (file-backed) source glob can't enumerate the whole tree. Copying the partial
        // listing would silently drop files while reporting success, so the transfer must abort.
        var src = new Mock<IFileSystemBackend>().AllowingMoveOut().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = [], Truncated = true, Total = 500
            }));

        var dst = new Mock<IFileSystemBackend>();
        var srcRes = new FileSystemResolution(src.Object, "src", "/vault");
        var dstRes = new FileSystemResolution(dst.Object, "dst", "/sandbox");

        var result = await TransferToolDriver.MoveAsync(
            srcRes, dstRes, "/vault/src", "/sandbox/dst",
            overwrite: false, createDirectories: true, ct: CancellationToken.None);

        result["ok"]!.GetValue<bool>().ShouldBeFalse();
        result["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");
        result["message"]!.GetValue<string>().ShouldContain("500");

        dst.Verify(b => b.WriteChunksAsync(It.IsAny<string>(),
            It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        src.Verify(b => b.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CopyAsync_SkipsDirectoryEntries()
    {
        var src = new Mock<IFileSystemBackend>().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["src/sub/", "src/sub/a.md"], Truncated = false, Total = 2
            }));
        src.Setup(b => b.ReadChunksAsync("src/sub/a.md", It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("A")));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);

        var srcRes = new FileSystemResolution(src.Object, "src", "/vault");
        var dstRes = new FileSystemResolution(dst.Object, "dst", "/sandbox");

        var result = await TransferToolDriver.CopyAsync(
            srcRes, dstRes, "/vault/src", "/sandbox/dst",
            overwrite: false, createDirectories: true, ct: CancellationToken.None);

        result["summary"]!["transferred"]!.GetValue<int>().ShouldBe(1);
        result["summary"]!["failed"]!.GetValue<int>().ShouldBe(0);
        dst.Verify(b => b.WriteChunksAsync("dst/sub/a.md",
            It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
            false, true, It.IsAny<CancellationToken>()), Times.Once);
        dst.Verify(b => b.WriteChunksAsync(It.Is<string>(p => p.EndsWith("/")),
            It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (Mock<IFileSystemBackend> Source, Mock<IFileSystemBackend> Destination) Ends(
        IReadOnlyList<string> entries, IReadOnlyList<string>? links = null, FsInfoResult? there = null)
    {
        var src = new Mock<IFileSystemBackend>().AllowingMoveOut().HoldingDirectory("src");
        src.Setup(b => b.GlobAsync("src", "**/*", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = entries, Truncated = false, Total = entries.Count, Links = links
            }));
        src.Setup(b => b.ReadChunksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerableTestHelpers.ToAsyncEnumerable(Encoding.UTF8.GetBytes("X")));
        src.Setup(b => b.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
            {
                Status = "trashed", Message = "", OriginalPath = "src", TrashPath = ""
            }));

        var dst = new Mock<IFileSystemBackend>();
        dst.Setup(b => b.InfoAsync("dst", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsInfoResult>.Ok(there ?? new FsInfoResult { Exists = false, Path = "dst" }));
        dst.Setup(b => b.WriteChunksAsync(
                It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);
        return (src, dst);
    }

    private static Task<System.Text.Json.Nodes.JsonNode> RunAsync(
        bool move, (Mock<IFileSystemBackend> Source, Mock<IFileSystemBackend> Destination) ends, bool overwrite = false)
    {
        var (src, dst) = (new FileSystemResolution(ends.Source.Object, "src", "/vault"), new FileSystemResolution(ends.Destination.Object, "dst", "/sandbox"));
        return move
            ? TransferToolDriver.MoveAsync(src, dst, "/vault/src", "/sandbox/dst", overwrite)
            : TransferToolDriver.CopyAsync(src, dst, "/vault/src", "/sandbox/dst", overwrite);
    }

    private static void NothingChanged((Mock<IFileSystemBackend> Source, Mock<IFileSystemBackend> Destination) ends)
    {
        ends.Destination.Verify(b => b.WriteChunksAsync(It.IsAny<string>(), It.IsAny<IAsyncEnumerable<ReadOnlyMemory<byte>>>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        ends.Source.Verify(b => b.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Neither a link nor an empty directory is anything a stream of bytes carries: they went with the source, and the
    // move answered ok.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAStreamCannotCarry_IsNamed_AndAMoveKeepsItsSource(bool move)
    {
        var ends = Ends(["src/a.md", "src/empty/", "src/full/", "src/full/b.md", "src/linked/"], ["src/linked/link"]);

        var result = await RunAsync(move, ends);

        result["status"]!.GetValue<string>().ShouldBe("partial");
        result["summary"]!["transferred"]!.GetValue<int>().ShouldBe(2);
        result["summary"]!["skipped"]!.GetValue<int>().ShouldBe(2);
        var skipped = result["entries"]!.AsArray().Where(e => e!["status"]!.GetValue<string>() == "skipped").ToList();
        skipped.Select(e => e!["source"]!.GetValue<string>()).ShouldBe(["/vault/src/empty/", "/vault/src/linked/link"], ignoreOrder: true);
        skipped.ShouldAllBe(e => e!["error"] != null);
        (result["note"] is not null).ShouldBe(move);
        ends.Source.Verify(b => b.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // File by file, the ones with no namesake were already across before the first that had one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADirectoryAlreadyThere_IsLeftAsItWas_UnlessToldToOverwrite(bool move)
    {
        var there = new FsInfoResult { Exists = true, Path = "dst", IsDirectory = true };

        var refusing = Ends(["src/a.md"], there: there);
        var refused = await RunAsync(move, refusing);
        refused["errorCode"]!.GetValue<string>().ShouldBe("already_exists");
        refused["message"]!.GetValue<string>().ShouldContain("/sandbox/dst");
        refused["hint"]!.GetValue<string>().ShouldContain("overwrite");
        NothingChanged(refusing);

        (await RunAsync(move, Ends(["src/a.md"], there: there), overwrite: true))["status"]!.GetValue<string>().ShouldBe("ok");
    }

    [Fact]
    public async Task ADirectoryOntoAFile_IsRefused_ThoughToldToOverwrite()
    {
        var ends = Ends(["src/a.md"], there: new FsInfoResult { Exists = true, Path = "dst", IsDirectory = false });

        (await RunAsync(move: false, ends, overwrite: true))["errorCode"]!.GetValue<string>().ShouldBe("already_exists");

        NothingChanged(ends);
    }

    // It made nothing, and answered ok.
    [Fact]
    public async Task ACopyWithNothingToStream_SaysSo()
    {
        var ends = Ends(["src/empty/"]);

        (await RunAsync(move: false, ends))["errorCode"]!.GetValue<string>().ShouldBe("unsupported_operation");
    }
}