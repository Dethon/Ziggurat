using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// A copy or a move within one disk root, through the mount that serves it: what would refuse it is found before anything
// changes, and what is there afterwards is the whole of the source.
public sealed class DiskTransferTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("transfer-").FullName;

    // Another filesystem of the machine, where a rename cannot reach: /dev/shm on Linux, and elsewhere the same disk.
    private readonly string _elsewhere = Directory.CreateDirectory(Path.Combine(
        Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath(), $"transfer-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        Directory.Delete(_root, true);
        Directory.Delete(_elsewhere, true);
    }

    public enum Way
    {
        Copy,
        Move
    }

    private static DiskFileSystem Mount(string root) => new("disk", "A disk.", new LocalFileSystemClient(), new LibraryPathConfig(root), Arriving.Aside);

    private async Task<ToolErrorResult?> TransferAsync(
        Way way, string source, string destination, bool overwrite = false, bool createDirectories = true, string? root = null)
    {
        var mount = Mount(root ?? _root);
        if (way == Way.Copy)
        {
            return (await mount.CopyAsync(source, destination, overwrite, createDirectories, CancellationToken.None))
                .TryGetValue(out _, out var notCopied) ? null : notCopied;
        }

        return (await mount.MoveAsync(source, destination, overwrite, createDirectories, CancellationToken.None))
            .TryGetValue(out _, out var notMoved) ? null : notMoved;
    }

    private void Write(params (string Path, string Content)[] files) => files.ToList().ForEach(file =>
    {
        var path = Path.Combine(_root, file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, file.Content);
    });

    // Every entry under the root, a directory with a slash, a link with where it leads and a file with what it says.
    private IReadOnlyList<string> Held(string? root = null) =>
    [
        .. Under(root ?? _root).Select(path => Path.GetRelativePath(root ?? _root, path) switch
        {
            var name when new FileInfo(path).LinkTarget is { } target => $"{name} -> {target}",
            var name when Directory.Exists(path) => name + "/",
            var name => $"{name}={File.ReadAllText(path)}"
        }).Order(StringComparer.Ordinal)
    ];

    private static IEnumerable<string> Under(string directory) =>
        Directory.GetFileSystemEntries(directory).SelectMany(path =>
            new FileInfo(path).LinkTarget is null && Directory.Exists(path) ? Under(path).Prepend(path) : [path]);

    [Theory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task ADirectoryAlreadyThere_IsLeftAsItWas_UnlessToldToOverwrite(Way way)
    {
        Write(("new/a.txt", "1"), ("new/b.txt", "1"), ("old/b.txt", "0"));
        var before = Held();

        var refused = await TransferAsync(way, "new", "old");

        refused!.ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);
        refused.Message.ShouldContain("old");
        refused.Hint.ShouldNotBeNull().ShouldContain("overwrite");
        Held().ShouldBe(before);
    }

    [Theory]
    [InlineData(Way.Copy, new[] { "new/", "new/a.txt=1", "new/sub/", "new/sub/c.txt=1" })]
    [InlineData(Way.Move, new string[0])]
    public async Task ADirectoryToldToOverwrite_IsMergedIntoTheOneThere(Way way, string[] source)
    {
        Write(("new/a.txt", "1"), ("new/sub/c.txt", "1"), ("old/a.txt", "0"), ("old/sub/kept.txt", "0"));

        (await TransferAsync(way, "new", "old", overwrite: true)).ShouldBeNull();

        Held().ShouldBe([.. source, "old/", "old/a.txt=1", "old/sub/", "old/sub/c.txt=1", "old/sub/kept.txt=0"]);
    }

    [Theory]
    [InlineData(Way.Copy, false)]
    [InlineData(Way.Copy, true)]
    [InlineData(Way.Move, false)]
    [InlineData(Way.Move, true)]
    public async Task AFile_ReplacesTheOneThere_OnlyWhenToldTo(Way way, bool overwrite)
    {
        Write(("new.txt", "1"), ("old.txt", "0"));

        var refused = await TransferAsync(way, "new.txt", "old.txt", overwrite);

        refused?.ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);
        (refused is null).ShouldBe(overwrite);
        File.ReadAllText(Path.Combine(_root, "old.txt")).ShouldBe(overwrite ? "1" : "0");
        File.Exists(Path.Combine(_root, "new.txt")).ShouldBe(way == Way.Copy || !overwrite);
    }

    // Found only on reaching it, the first files were already across.
    [Theory]
    [InlineData(Way.Copy, "new", "old", "old/z")]
    [InlineData(Way.Move, "new", "old", "old/z")]
    [InlineData(Way.Copy, "new/a.txt", "old", null)]
    [InlineData(Way.Move, "new/a.txt", "old", null)]
    [InlineData(Way.Copy, "new", "file.txt", null)]
    [InlineData(Way.Move, "new", "file.txt", null)]
    public async Task ADirectoryAndAFileOfOneName_AreNeverTakenForEachOther(Way way, string source, string destination, string? within)
    {
        Write(("new/a.txt", "1"), ("new/z/deep.txt", "1"), ("old/z", "0"), ("file.txt", "0"));
        var before = Held();

        var refused = await TransferAsync(way, source, destination, overwrite: true);

        refused!.ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);
        refused.Message.ShouldContain($"'{destination}'");
        // A name its caller did not give is told apart from what is kept of a failure.
        if (within is not null)
        {
            refused.Message.ShouldNotContain(within);
            refused.Hint.ShouldNotBeNull().ShouldContain($"'{within}'");
        }

        Held().ShouldBe(before);
    }

    // A copy into itself went on copying what it had just made; a move into itself lost it.
    [Theory]
    [InlineData(Way.Copy, "a/deep/er")]
    [InlineData(Way.Move, "a/deep/er")]
    [InlineData(Way.Copy, "door/er")]
    [InlineData(Way.Move, "door/er")]
    [InlineData(Way.Copy, "a")]
    [InlineData(Way.Move, "a")]
    public async Task ADirectory_IsNeverPutInsideItself(Way way, string destination)
    {
        Write(("a/x.txt", "1"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "door"), Path.Combine(_root, "a"));
        var before = Held();

        (await TransferAsync(way, "a", destination, overwrite: true))!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);

        Held().ShouldBe(before);
    }

    [Theory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task ADirectory_IsRaisedIntoTheOneAroundIt_UnlessThatWouldWriteOverItself(Way way)
    {
        Write(("up/in/x.txt", "1"), ("up/y.txt", "0"));

        (await TransferAsync(way, "up/in", "up", overwrite: true)).ShouldBeNull();

        Held().ShouldBe(way == Way.Copy
            ? ["up/", "up/in/", "up/in/x.txt=1", "up/x.txt=1", "up/y.txt=0"]
            : ["up/", "up/x.txt=1", "up/y.txt=0"]);

        Write(("top/in/in/x.txt", "1"), ("top/in/x.txt", "2"));
        var before = Held();
        (await TransferAsync(way, "top/in", "top", overwrite: true)).ShouldNotBeNull();
        Held().ShouldBe(before);
    }

    [Theory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task EachReasonToRefuse_HasItsOwnCode_AndMakesNothing(Way way)
    {
        Write(("a.txt", "1"), ("file.txt", "0"));
        var before = Held();

        (await TransferAsync(way, "gone.txt", "b/c.txt"))!.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        (await TransferAsync(way, "a.txt", "file.txt/c.txt"))!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        (await TransferAsync(way, "a.txt", "none/c.txt", createDirectories: false))!.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        (await TransferAsync(way, "a.txt", "a.txt", overwrite: true))!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);

        Held().ShouldBe(before);
    }

    // ".." is judged by where it lands, so a name that only holds two dots is a name.
    [Theory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task EitherEndOutsideTheRoot_IsRefused_AndADotDotInANameIsNot(Way way)
    {
        Write(("a.txt", "1"), ("v1..2.txt", "1"));
        var outside = Path.Combine("..", Path.GetFileName(_elsewhere), "a.txt");

        (await TransferAsync(way, "a.txt", outside))!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        (await TransferAsync(way, Path.Combine(_root, "..", "etc"), "b.txt"))!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        (await TransferAsync(way, Path.Combine(_root, "v1..2.txt"), "movies/v1..3.txt")).ShouldBeNull();

        File.Exists(Path.Combine(_root, "movies", "v1..3.txt")).ShouldBeTrue();
    }

    // Followed, a link's target would be copied out of wherever it is; dropped, the copy was not the whole of it.
    [Theory]
    [InlineData(Way.Copy, false)]
    [InlineData(Way.Move, false)]
    [InlineData(Way.Copy, true)]
    [InlineData(Way.Move, true)]
    public async Task ALink_IsCarriedAsTheLinkItIs(Way way, bool merged)
    {
        Write(("src/real.txt", "1"), ("outside/secret.txt", "s"));
        var outside = Path.Combine(_root, "outside");
        Directory.CreateSymbolicLink(Path.Combine(_root, "src", "dir"), outside);
        File.CreateSymbolicLink(Path.Combine(_root, "src", "file"), Path.Combine("..", "outside", "secret.txt"));
        File.CreateSymbolicLink(Path.Combine(_root, "src", "broken"), "nowhere");
        if (merged)
        {
            Write(("dst/file", "0"), ("dst/kept.txt", "0"));
        }

        (await TransferAsync(way, "src", "dst", overwrite: merged)).ShouldBeNull();

        Held(Path.Combine(_root, "dst")).ShouldBe(
        [
            "broken -> nowhere", $"dir -> {outside}", "file -> ../outside/secret.txt",
            .. merged ? ["kept.txt=0"] : Array.Empty<string>(), "real.txt=1"
        ]);
        Held(outside).ShouldBe(["secret.txt=s"]);
        Directory.Exists(Path.Combine(_root, "src")).ShouldBe(way == Way.Copy);
    }

    // Put where the file it leads to is, a link takes the only copy's place and leads to itself.
    [Theory]
    [InlineData(Way.Copy, "v2", "v1")]
    [InlineData(Way.Move, "v2", "v1")]
    [InlineData(Way.Copy, "v3", "v1")]
    [InlineData(Way.Move, "v3", "v1")]
    [InlineData(Way.Copy, "v2/data.bin", "v1/data.bin")]
    [InlineData(Way.Move, "v2/data.bin", "v1/data.bin")]
    [InlineData(Way.Copy, "v4", "far/v1")]
    [InlineData(Way.Move, "v4", "far/v1")]
    public async Task ALinkOntoTheFileItLeadsTo_IsRefused(Way way, string source, string destination)
    {
        Write(("v1/data.bin", "the only copy"), ("v2/a.txt", "1"), ("v3/a.txt", "1"), ("v4/a.txt", "1"), ("far/v1/data.bin", "another"));
        File.CreateSymbolicLink(Path.Combine(_root, "v2", "data.bin"), Path.Combine("..", "v1", "data.bin"));
        // By another link, and through a directory that is one.
        Directory.CreateSymbolicLink(Path.Combine(_root, "latest"), Path.Combine(_root, "v2"));
        File.CreateSymbolicLink(Path.Combine(_root, "v3", "data.bin"), Path.Combine(_root, "latest", "data.bin"));
        // Out of where a linked directory really is.
        Directory.CreateSymbolicLink(Path.Combine(_root, "near"), "far/v1");
        File.CreateSymbolicLink(Path.Combine(_root, "v4", "data.bin"), "../near/../v1/data.bin");
        var before = Held();

        (await TransferAsync(way, source, destination, overwrite: true))!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);

        Held().ShouldBe(before);
    }

    // Written through, the file it leads to would be the one replaced, wherever that is.
    [Theory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task AFileOntoALinkInTheDirectoryThere_ReplacesTheLink(Way way)
    {
        Write(("src/a.txt", "1"), ("outside/a.txt", "0"));
        Directory.CreateDirectory(Path.Combine(_root, "dst"));
        File.CreateSymbolicLink(Path.Combine(_root, "dst", "a.txt"), Path.Combine(_root, "outside", "a.txt"));

        (await TransferAsync(way, "src", "dst", overwrite: true)).ShouldBeNull();

        Held(Path.Combine(_root, "dst")).ShouldBe(["a.txt=1"]);
        Held(Path.Combine(_root, "outside")).ShouldBe(["a.txt=0"]);
    }

    // Between two disks of one mount a move is a copy and a delete: the links and the empty directories went with the source.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMoveToAnotherDisk_TakesTheWholeOfIt(bool merged)
    {
        Write(("src/real.txt", "1"), ("src/sub/deep.txt", "1"));
        Directory.CreateDirectory(Path.Combine(_root, "src", "empty"));
        File.CreateSymbolicLink(Path.Combine(_root, "src", "link"), "real.txt");
        var destination = Path.Combine(_elsewhere, "dst");
        if (merged)
        {
            Directory.CreateDirectory(destination);
        }

        (await TransferAsync(Way.Move, Path.Combine(_root, "src"), destination, overwrite: merged, root: "/")).ShouldBeNull();

        Held(destination).ShouldBe(["empty/", "link -> real.txt", "real.txt=1", "sub/", "sub/deep.txt=1"]);
        Held().ShouldBeEmpty();
    }

    [Fact]
    public async Task ATrashOnAnotherDisk_TakesTheWholeOfIt()
    {
        Write(("src/real.txt", "1"));
        File.CreateSymbolicLink(Path.Combine(_root, "src", "link"), "real.txt");

        var trashed = await new LocalFileSystemClient().MoveToTrashIn(Path.Combine(_root, "src"), _elsewhere);

        Held(trashed).ShouldBe(["link -> real.txt", "real.txt=1"]);
        Held().ShouldBeEmpty();
    }

    // Half a copy left where nothing was reads as the whole of it.
    [SkippableFact]
    public async Task AMoveToAnotherDiskThatFails_LeavesTheSource_AndNothingWhereItWasGoing()
    {
        Skip.If(DiskModes.AreIgnored, "needs a file its owner cannot read");

        Write(("src/a.txt", "1"), ("src/z.txt", "1"));
        var destination = Path.Combine(_elsewhere, "dst");

        var refused = await DiskModes.WithAsync(Path.Combine(_root, "src", "z.txt"), UnixFileMode.None,
            () => TransferAsync(Way.Move, Path.Combine(_root, "src"), destination, root: "/"));

        refused!.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        Directory.Exists(destination).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(_root, "src")).Length.ShouldBe(2);
    }

    // The disk's own words hold the place on disk, which nobody asked by.
    [SkippableTheory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task WhatTheDiskRefuses_IsToldByTheNamesItWasAskedBy(Way way)
    {
        Skip.If(DiskModes.AreIgnored, "needs a directory its owner cannot write to");

        Write(("src/a.txt", "1"), ("shut/x.txt", "0"));
        await WithoutWritingTo("shut", async () =>
        {
            var refused = await TransferAsync(way, "src/a.txt", "shut/a.txt");
            var kept = await new RemoveTool(new LocalFileSystemClient(), new LibraryPathConfig(_root)).Run("shut/x.txt", CancellationToken.None);

            refused!.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
            $"{refused.Message} {refused.Hint}".ShouldNotContain(_root);
            kept.TryGetValue(out _, out var notRemoved).ShouldBeFalse();
            $"{notRemoved!.Message} {notRemoved.Hint}".ShouldNotContain(_root);
            return refused;
        });
    }

    // "Only partly" sends its caller to compare two files, so it is said where something did land and nowhere else.
    [SkippableTheory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task AFileTheDiskWillNotReplace_IsToldAsUntouched(Way way)
    {
        Skip.If(DiskModes.AreIgnored, "needs what its owner cannot write to");

        Write(("new.txt", "1"), ("shut/x.txt", "0"));
        var before = Held();

        // A copy writes into the file that is there, and a move takes its place in the directory.
        var refused = await WithoutWritingTo(way == Way.Copy ? "shut/x.txt" : "shut", () => TransferAsync(way, "new.txt", "shut/x.txt", overwrite: true));

        refused!.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        refused.Message.ShouldBe($"'new.txt' was not {(way == Way.Copy ? "copied" : "moved")} to 'shut/x.txt'.");
        Held().ShouldBe(before);
    }

    [SkippableTheory]
    [InlineData(Way.Copy)]
    [InlineData(Way.Move)]
    public async Task AMergeTheDiskStopsPartWay_IsToldAsPartlyDone(Way way)
    {
        Skip.If(DiskModes.AreIgnored, "needs what its owner cannot write to");

        Write(("up/src/sub/a.txt", "1"), ("dst/kept.txt", "0"));
        // Neither fails before something is across: a copy at the file in the directory it has just made, and a move at
        // taking away what it has emptied.
        var refused = way == Way.Copy
            ? await DiskModes.WithAsync(
                Path.Combine(_root, "up/src/sub/a.txt"), UnixFileMode.None, () => TransferAsync(way, "up/src", "dst", overwrite: true))
            : await WithoutWritingTo("up", () => TransferAsync(way, "up/src", "dst", overwrite: true));

        refused!.ErrorCode.ShouldBe(ToolError.Codes.PartialSuccess);
        Directory.Exists(Path.Combine(_root, "dst", "sub")).ShouldBeTrue();
    }

    private Task<T> WithoutWritingTo<T>(string path, Func<Task<T>> act) =>
        DiskModes.WithAsync(Path.Combine(_root, path), UnixFileMode.UserRead | UnixFileMode.UserExecute, act);

    // What a transfer to another filesystem could not carry has to be told of by the listing it goes by.
    [Fact]
    public async Task AListingOfEverything_TellsTheLinksItDoesNotFollow()
    {
        Write(("src/real.txt", "1"), ("src/sub/deep.txt", "1"));
        File.CreateSymbolicLink(Path.Combine(_root, "src", "sub", "link"), "deep.txt");
        Directory.CreateSymbolicLink(Path.Combine(_root, "src", "self"), Path.Combine(_root, "src"));

        (await Mount(_root).GlobAsync("src", "**/*", CancellationToken.None)).TryGetValue(out var all, out _).ShouldBeTrue();
        (await Mount(_root).GlobAsync("src", "**/*.txt", CancellationToken.None)).TryGetValue(out var some, out _).ShouldBeTrue();

        all!.Entries.ShouldBe(["src/real.txt", "src/sub/", "src/sub/deep.txt"]);
        all.Links.ShouldBe(["src/self", "src/sub/link"]);
        some!.Links.ShouldBeNull();
    }

    // Any failure to put a path in the trash was told as the path not being there.
    [Fact]
    public async Task ARemovalThatFails_IsNotAPathThatIsNotThere()
    {
        Write(("a.txt", "1"));
        File.WriteAllText(Path.Combine(_elsewhere, "file"), "");
        var tool = new RemoveTool(new LocalFileSystemClient(), new LibraryPathConfig(_root), Path.Combine(_elsewhere, "file", "trash"));

        (await tool.Run("gone.txt", CancellationToken.None)).TryGetValue(out _, out var gone).ShouldBeFalse();
        (await tool.Run("a.txt", CancellationToken.None)).TryGetValue(out _, out var failed).ShouldBeFalse();

        gone!.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        failed!.ErrorCode.ShouldNotBe(ToolError.Codes.NotFound);
        File.Exists(Path.Combine(_root, "a.txt")).ShouldBeTrue();
    }
}