using System.Runtime.Versioning;
using System.Text;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// A file written over as text is the file it was, as one copied over is (ArrivingFilesTests).
public sealed class WrittenOverAsTextTests : IDisposable
{
    private const string Old = "old words, and more of them than what comes after";
    private const string Edit = "edit";
    private const string Create = "create";
    private const string Latin = "latin1";

    private readonly string _root = Directory.CreateTempSubdirectory("written-over-").FullName;
    private readonly string _beside = Directory.CreateTempSubdirectory("written-over-beside-").FullName;

    public void Dispose()
    {
        Directory.Delete(_root, true);
        Directory.Delete(_beside, true);
    }

    // Edited by way of a file beside it, a script could be run no more, and every other name of the file kept the old words.
    [SkippableTheory]
    [UnsupportedOSPlatform("windows")]
    [InlineData(Edit)]
    [InlineData(Create)]
    public async Task AFile_KeepsItsMode_AndItsOtherNames(string way)
    {
        Skip.If(OperatingSystem.IsWindows(), "No modes");
        const UnixFileMode script = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
        await File.WriteAllTextAsync(In("run.sh"), Old);
        File.SetUnixFileMode(In("run.sh"), script);
        File.CreateHardLink(In("same.sh"), In("run.sh"));

        (await WriteAsync(way, "run.sh")).ShouldBeNull();

        File.GetUnixFileMode(In("run.sh")).ShouldBe(script);
        (await File.ReadAllTextAsync(In("same.sh"))).ShouldBe("new");
        Directory.GetFiles(_beside, "*", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Edit)]
    [InlineData(Create)]
    public async Task ALink_StaysTheLinkItIs_AndWhatItLeadsToIsWritten(string way)
    {
        Directory.CreateDirectory(In("real"));
        await File.WriteAllTextAsync(In("real/file.txt"), Old);
        File.CreateSymbolicLink(In("link.txt"), "real/file.txt");

        (await WriteAsync(way, "link.txt")).ShouldBeNull();

        new FileInfo(In("link.txt")).LinkTarget.ShouldBe("real/file.txt");
        (await File.ReadAllTextAsync(In("real/file.txt"))).ShouldBe("new");
    }

    [Theory]
    [InlineData(Edit)]
    [InlineData(Create)]
    public async Task WhatLiesBesideIt_IsNobodysToTake(string way)
    {
        await File.WriteAllTextAsync(In("file.txt"), Old);
        await File.WriteAllTextAsync(In("file.txt.tmp"), "somebody's own");

        (await WriteAsync(way, "file.txt")).ShouldBeNull();

        Directory.GetFiles(_root).Select(Path.GetFileName).ShouldBe(["file.txt", "file.txt.tmp"], ignoreOrder: true);
        (await File.ReadAllTextAsync(In("file.txt.tmp"))).ShouldBe("somebody's own");
    }

    [SkippableTheory]
    [UnsupportedOSPlatform("windows")]
    [InlineData(Edit)]
    [InlineData(Create)]
    public async Task AFileMarkedReadOnly_IsRefused_ByTheCallersNameForIt(string way)
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        await File.WriteAllTextAsync(In("file.txt"), Old);

        var refused = (await DiskModes.WithAsync(In("file.txt"), UnixFileMode.UserRead, () => WriteAsync(way, "file.txt"))).ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        refused.Message.ShouldBe("'file.txt' was not written.");
        refused.Hint.ShouldNotBeNull().ShouldNotContain(_root);
        (await File.ReadAllTextAsync(In("file.txt"))).ShouldBe(Old);
    }

    // The mark a file opens with is part of it: without one a spreadsheet reads its accents wrong, and a shell its script.
    [Theory]
    [InlineData("utf-8", true)]
    [InlineData("utf-8", false)]
    [InlineData("utf-16", true)]
    [InlineData("utf-16BE", true)]
    public async Task AnEditedFile_StaysInItsEncoding(string name, bool marked)
    {
        var encoding = Encoding.GetEncoding(name);
        byte[] bytes(string text) => [.. marked ? encoding.GetPreamble() : [], .. encoding.GetBytes(text)];
        await File.WriteAllBytesAsync(In("file.txt"), bytes("old añil"));

        Refused(await Mount.EditAsync("file.txt", [new TextEdit("old", "new")], CancellationToken.None)).ShouldBeNull();

        (await File.ReadAllBytesAsync(In("file.txt"))).ShouldBe(bytes("new añil"));
    }

    // A spreadsheet saved by an old program: read as text its accents are no characters, and writing it back put a
    // question mark in the place of every one, all over the file.
    [Theory]
    [InlineData(Latin)]
    [InlineData("utf-16")]
    public async Task AFileThatDoesNotReadBackAsItIs_IsRefused_AndLeftAlone(string name)
    {
        byte[] bytes = name == Latin
            ? [.. Encoding.Latin1.GetBytes("old añil")]
            : [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("old añil"), 0x41];
        await File.WriteAllBytesAsync(In("file.csv"), bytes);

        var refused = Refused(await Mount.EditAsync("file.csv", [new TextEdit("old", "new")], CancellationToken.None)).ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Message.ShouldStartWith("'file.csv'");
        (await File.ReadAllBytesAsync(In("file.csv"))).ShouldBe(bytes);
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task AFileNobodyMayRead_IsRefused_ByTheCallersNameForIt()
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        await File.WriteAllTextAsync(In("key.txt"), Old);

        var refusals = await DiskModes.WithAsync(In("key.txt"), UnixFileMode.UserWrite, async () => new[]
        {
            Refused(await Mount.ReadAsync("key.txt", null, null, CancellationToken.None)),
            Refused(await Mount.EditAsync("key.txt", [new TextEdit(Old, "new")], CancellationToken.None)),
            Refused(await Mount.ReadBlobAsync("key.txt", 0, 10, CancellationToken.None))
        });

        refusals.Select(refused => refused.ShouldNotBeNull().ErrorCode).ShouldAllBe(code => code == ToolError.Codes.PermissionDenied);
        refusals.Select(refused => refused!.Message).ShouldAllBe(said => said == "'key.txt' could not be read.");
        refusals.Select(refused => refused!.Hint).Where(said => said!.Contains(_root)).ShouldBeEmpty();
    }

    // Where the server keeps the mount is no path of its caller's.
    [Fact]
    public async Task ARefusal_NeverNamesTheServersOwnDirectory()
    {
        await File.WriteAllTextAsync(In("file.txt"), Old);
        var ct = CancellationToken.None;
        ToolErrorResult?[] refusals =
        [
            .. await Task.WhenAll(new[] { "../out.txt", "missing/file.txt", "file.txt/inner.txt" }.Select(async path =>
                Refused(await Mount.CreateAsync(path, "new", overwrite: false, createDirectories: path.StartsWith("file"), ct)))),
            Refused(await Mount.EditAsync("../out.txt", [new TextEdit("a", "b")], ct)),
            Refused(await Mount.ReadAsync("../out.txt", null, null, ct)),
            Refused(await Mount.InfoAsync("../out.txt", ct)),
            Refused(await Mount.CopyAsync("../out.txt", "copy.txt", false, true, ct)),
            Refused(await Mount.MoveAsync("file.txt", "../out.txt", false, true, ct)),
            Refused(await Mount.DeleteAsync("../out.txt", ct)),
            Refused(await Mount.ReadBlobAsync("../out.txt", 0, 10, ct))
        ];

        refusals.ShouldAllBe(refused => refused != null);
        refusals.Select(refused => $"{refused!.Message} {refused.Hint}").Where(said => said.Contains(_root)).ShouldBeEmpty();
    }

    private TextDiskFileSystem Mount => new(
        "disk", "A disk.", new LocalFileSystemClient(), new LibraryPathConfig(_root), null, new ArrivingFiles(_beside, TimeProvider.System));

    private string In(string path) => Path.Combine(_root, path);

    private async Task<ToolErrorResult?> WriteAsync(string way, string path) => way switch
    {
        Edit => Refused(await Mount.EditAsync(path, [new TextEdit(Old, "new")], CancellationToken.None)),
        _ => Refused(await Mount.CreateAsync(path, "new", overwrite: true, createDirectories: true, CancellationToken.None))
    };

    private static ToolErrorResult? Refused<T>(FsResult<T> result) where T : class =>
        result.TryGetValue(out _, out var error) ? null : error;
}