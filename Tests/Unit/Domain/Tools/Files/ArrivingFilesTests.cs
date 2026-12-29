using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Win32.SafeHandles;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// What the disk itself makes of a file that arrives in parts. That one cut halfway leaves its mount as it was is held on
// every mount at once (FilesArrivingOnEveryMountTests).
public sealed class ArrivingFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("arrives-").FullName;
    private readonly string _beside = Directory.CreateTempSubdirectory("arrives-beside-").FullName;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    public void Dispose()
    {
        Directory.Delete(_root, true);
        Directory.Delete(_beside, true);
    }

    [SkippableTheory]
    [UnsupportedOSPlatform("windows")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOverwrittenFile_KeepsItsMode_AndANewOneHasAWritesOwn(bool there)
    {
        Skip.If(OperatingSystem.IsWindows(), "No modes");
        const UnixFileMode script = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
        await File.WriteAllTextAsync(In("written"), "by a plain write");
        if (there)
        {
            await File.WriteAllTextAsync(In("run.sh"), "old");
            File.SetUnixFileMode(In("run.sh"), script);
        }

        (await SendAsync("run.sh", "one ", "two")).ShouldBeNull();

        (await File.ReadAllTextAsync(In("run.sh"))).ShouldBe("one two");
        File.GetUnixFileMode(In("run.sh")).ShouldBe(there ? script : File.GetUnixFileMode(In("written")));
    }

    // Whose it is, its group, its access list and its label are the file's own, and so is every other name it has.
    [Fact]
    public async Task AnOverwrittenFile_IsTheFileItWas()
    {
        await File.WriteAllTextAsync(In("file.txt"), "old, and longer than what comes after it");
        File.CreateHardLink(In("same.txt"), In("file.txt"));

        (await SendAsync("file.txt", "one ", "two")).ShouldBeNull();

        (await File.ReadAllTextAsync(In("same.txt"))).ShouldBe("one two");
    }

    // A directory shared by a group gives it to every file made there.
    [SkippableTheory]
    [InlineData("shared/file.txt")]
    [InlineData("shared/deeper/file.txt")]
    public async Task ANewFile_IsWhatItsDirectoryMakesOfOne(string path)
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        var groups = (await RunAsync("id", "-G")).Split(' ');
        Skip.If(groups.Length < 2, "One group alone");
        Directory.CreateDirectory(In("shared"));
        await RunAsync("chgrp", groups[^1], In("shared"));
        await RunAsync("chmod", "g+s", In("shared"));

        (await SendAsync(path, "one ", "two")).ShouldBeNull();

        await File.WriteAllTextAsync(In("shared/written"), "by a plain write");
        (await RunAsync("stat", "-c", "%g %a", In(path))).ShouldBe(await RunAsync("stat", "-c", "%g %a", In("shared/written")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALink_StaysTheLinkItIs_AndWhatItLeadsToIsWritten(bool leadsSomewhere)
    {
        Directory.CreateDirectory(In("real"));
        if (leadsSomewhere)
        {
            await File.WriteAllTextAsync(In("real/file.txt"), "old");
        }

        File.CreateSymbolicLink(In("link.txt"), "real/file.txt");

        (await SendAsync("link.txt", "one ", "two")).ShouldBeNull();

        new FileInfo(In("link.txt")).LinkTarget.ShouldBe("real/file.txt");
        (await File.ReadAllTextAsync(In("real/file.txt"))).ShouldBe("one two");
    }

    // Before the rest of a long file is sent for nothing, and by the disk's own word for it.
    [SkippableTheory]
    [InlineData("old.txt", UnixFileMode.UserRead, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)]
    [InlineData("new.txt", UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixFileMode.UserRead | UnixFileMode.UserExecute)]
    [InlineData("deeper/new.txt", UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixFileMode.UserRead | UnixFileMode.UserExecute)]
    public async Task WhereNothingMayBeWritten_TheFirstPartIsRefused(string path, UnixFileMode file, UnixFileMode directory)
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        await File.WriteAllTextAsync(In("old.txt"), "old");

        var refused = (await DiskModes.WithAsync(In("old.txt"), file, () => DiskModes.WithAsync(_root, directory, () => TakeAsync(Part(path, "one ")))))
            .ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        refused.Message.ShouldBe($"'{path}' was not written.");
        refused.Hint.ShouldNotBeNull().ShouldNotContain(_root);
        (await File.ReadAllTextAsync(In("old.txt"))).ShouldBe("old");
        Kept.ShouldBeEmpty();
    }

    [SkippableFact]
    public async Task IntoADirectoryItsModeCloses_NothingIsPut_AndNothingOfItIsKept()
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        Directory.CreateDirectory(In("closed"));

        var refused = (await DiskModes.WithAsync(In("closed"), UnixFileMode.None, () => SendAsync("closed/file.txt", "whole"))).ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        Kept.ShouldBeEmpty();
    }

    // Only what the file holds can change there, and none of it is a file beside it.
    [SkippableFact]
    public async Task AFileOneMayWrite_WhereNoNewOneMayBeMade_IsWritten()
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        await File.WriteAllTextAsync(In("old.txt"), "old, and longer than what comes after it");

        (await DiskModes.WithAsync(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute, () => SendAsync("old.txt", "one ", "two"))).ShouldBeNull();

        (await File.ReadAllTextAsync(In("old.txt"))).ShouldBe("one two");
        Kept.ShouldBeEmpty();
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileKeptOnAnotherDisk_LandsWhole_AndLeavesNothingOnEither(bool there)
    {
        Skip.IfNot(Directory.Exists("/dev/shm"), "No second disk");
        if (there)
        {
            await File.WriteAllTextAsync(In("file.txt"), "old");
        }

        var other = Directory.CreateDirectory($"/dev/shm/arrives-{Guid.NewGuid():N}").FullName;
        try
        {
            (await SendAsync(Disk(other), "file.txt", "one ", "two")).ShouldBeNull();

            (await File.ReadAllTextAsync(In("file.txt"))).ShouldBe("one two");
            Directory.GetFileSystemEntries(_root).ShouldBe([In("file.txt")]);
            Directory.GetFiles(other, "*", SearchOption.AllDirectories).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(other, true);
        }
    }

    [SkippableFact]
    public async Task ADiskThatTakesNoDirectoryOfTheServers_StillTakesAFileDeeperIn()
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        Directory.CreateDirectory(In("open"));

        (await DiskModes.WithAsync(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute, () => SendAsync(Disk(_root), "open/file.txt", "one ", "two")))
            .ShouldBeNull();

        (await File.ReadAllTextAsync(In("open/file.txt"))).ShouldBe("one two");
    }

    [SkippableFact]
    public async Task ADevice_IsWrittenTo_AndNeverReplaced()
    {
        Skip.IfNot(File.Exists("/dev/full"), "No devices");

        (await SendAsync(Disk(_beside, "/dev"), "null", "one ", "two")).ShouldBeNull();
        var full = (await SendAsync(Disk(_beside, "/dev"), "full", "one ", "two")).ShouldNotBeNull();

        full.Message.ShouldBe("'full' was not written.");
        full.Hint.ShouldBe("No space left on device. What was there before is as it was.");
        Kept.ShouldBeEmpty();
    }

    // A file its own owner may open for writing and the kernel lets nobody write.
    [SkippableFact]
    public async Task AFileNothingCanBeWrittenTo_IsSaidToBeAsItWas()
    {
        Skip.IfNot(File.Exists("/proc/self/uid_map"), "No such file");

        var refused = (await SendAsync(Disk(_beside, "/proc/self"), "uid_map", "one ", "two")).ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        refused.Hint.ShouldBe("Access to the path is denied. What was there before is as it was.");
        Kept.ShouldBeEmpty();
    }

    // A file sealed against being cut takes the new one and then, for the same reason, not the old one either. The only
    // whole copy of that is then the server's.
    [SkippableFact]
    public async Task WhereWhatWasThereCannotBePutBack_ItIsKept_AndTheFileIsNotSaidToBeAsItWas()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "No seals");
        const int allowSealing = 2, addSeals = 1033, shrink = 2;
        using var there = new FileStream(new SafeFileHandle(memfd_create("there", allowSealing), ownsHandle: true), FileAccess.ReadWrite, bufferSize: 0);
        var descriptor = there.SafeFileHandle.DangerousGetHandle().ToInt32();
        there.Write("old"u8);
        fcntl(descriptor, addSeals, shrink).ShouldBe(0);
        var part = Part("file.txt", "one two", last: true);

        var refused = Refused(await new ArrivingFiles(_beside, _clock).TakeAsync(
            part, new DiskPlace(new DiskEnd($"/proc/self/fd/{descriptor}", part.Path)), CancellationToken.None)).ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.PartialSuccess);
        refused.Message.ShouldBe("'file.txt' may be left half written.");
        refused.Hint.ShouldNotBeNull().ShouldEndWith(
            ". What was there before could not be put back: the server keeps it, and tries again every hour for a week.");
        Kept.Select(File.ReadAllText).ShouldContain("old");
    }

    [DllImport("libc")]
    private static extern int memfd_create(string name, uint flags);

    [DllImport("libc")]
    private static extern int fcntl(int descriptor, int command, int argument);

    // What the parts are kept as is on disk alone, so an outpost that came back goes on with one.
    [Fact]
    public async Task AServerStartedAgain_GoesOnWithWhatItHadKept_AndDropsWhatIsOld()
    {
        (await TakeAsync(Part("file.txt", "one "))).ShouldBeNull();
        (await SendAsync("whole.txt", "all of it")).ShouldBeNull();

        (await Disk(_beside).WriteBlobAsync(Part("file.txt", "two", 4, last: true), CancellationToken.None)).ShouldBeOk();
        (await File.ReadAllTextAsync(In("file.txt"))).ShouldBe("one two");

        (await TakeAsync(Part("file.txt", "three"))).ShouldBeNull();
        Kept.Count.ShouldBe(1);
        _ = new ArrivingFiles(_beside, new FakeTimeProvider(_clock.GetUtcNow() + TimeSpan.FromMinutes(61)));
        Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASlowTransfer_IsKeptFromItsLastPart_NotItsFirst()
    {
        var disk = Disk(_beside);
        foreach (var (word, at) in new[] { "one ", "two ", "3 of" }.Select((word, at) => (word, at)))
        {
            Refused(await disk.WriteBlobAsync(Part("file.txt", word, at * 4), CancellationToken.None)).ShouldBeNull();
            _clock.Advance(TimeSpan.FromMinutes(40));
        }

        Kept.Count.ShouldBe(1);
        _clock.Advance(TimeSpan.FromMinutes(21));
        Kept.ShouldBeEmpty();
    }

    // A copy that keeps failing is tried again under a new name each time, and each would hold its parts for an hour.
    [Fact]
    public async Task ATransferToOnePlaceAgainAndAgain_KeepsTheLastTwoAlone()
    {
        foreach (var transfer in new[] { "first", "second", "third" })
        {
            (await TakeAsync(Part("file.txt", "one ") with { Transfer = transfer })).ShouldBeNull();
            (await TakeAsync(Part("other.txt", "one ") with { Transfer = "other" + transfer })).ShouldBeNull();
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        Kept.Count.ShouldBe(4);
        (await TakeAsync(Part("file.txt", "two", 4) with { Transfer = "second" })).ShouldBeNull();
        (await TakeAsync(Part("file.txt", "two", 4) with { Transfer = "third" })).ShouldBeNull();
        (await TakeAsync(Part("file.txt", "two", 4) with { Transfer = "first" })).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task APartThatDoesNotGoOnFromTheLast_IsRefused_AndTheRestIsDropped(int offset)
    {
        await File.WriteAllTextAsync(In("file.txt"), "old");
        (await TakeAsync(Part("file.txt", "one "))).ShouldBeNull();

        var refused = (await TakeAsync(Part("file.txt", "two", offset, last: true))).ShouldNotBeNull();

        refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Hint.ShouldBe("Send the file again from its start: no part of it is kept any more.");
        (await File.ReadAllTextAsync(In("file.txt"))).ShouldBe("old");
        Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFileThatCameToThePlaceMeanwhile_IsNotReplacedByOneThatMayNot()
    {
        (await TakeAsync(Part("file.txt", "one ", overwrite: false))).ShouldBeNull();
        await File.WriteAllTextAsync(In("file.txt"), "somebody else's");

        (await TakeAsync(Part("file.txt", "two", 4, overwrite: false))).ShouldNotBeNull().ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);

        (await File.ReadAllTextAsync(In("file.txt"))).ShouldBe("somebody else's");
        Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEmptyFile_IsAFile()
    {
        (await SendAsync("empty.txt")).ShouldBeNull();

        new FileInfo(In("empty.txt")).Length.ShouldBe(0);
    }

    // Kept in a directory of the mount's own: no path of the mount's leads to them, by any name, nor by another case of
    // it, which some disks take for the same.
    [Fact]
    public async Task WhatIsKeptUnderTheRoot_HasNoPathOnTheMount()
    {
        var disk = Disk(_root);
        await File.WriteAllTextAsync(In("file.txt"), "old");
        File.CreateSymbolicLink(In("link"), ArrivingFiles.Name);
        (await disk.WriteBlobAsync(Part("file.txt", "one "), CancellationToken.None)).ShouldBeOk();
        var kept = Directory.GetFiles(In(ArrivingFiles.Name)).ShouldHaveSingleItem();

        foreach (var name in new[] { ArrivingFiles.Name, ArrivingFiles.Name.ToUpperInvariant(), "link" })
        {
            var path = $"{name}/{Path.GetFileName(kept)}";
            Refused(await disk.InfoAsync(path, CancellationToken.None)).ShouldNotBeNull();
            Refused(await disk.ReadBlobAsync(path, 0, 10, CancellationToken.None)).ShouldNotBeNull();
            Refused(await disk.DeleteAsync(path, CancellationToken.None)).ShouldNotBeNull();
            Refused(await disk.CopyAsync(path, "copy.txt", true, true, CancellationToken.None)).ShouldNotBeNull();
            Refused(await disk.GlobAsync(name, "**/*", CancellationToken.None)).ShouldNotBeNull();
        }

        (await disk.GlobAsync("", "**/*", CancellationToken.None)).ShouldBeOk().Value.Entries.ShouldBe(["file.txt"]);
        File.Exists(kept).ShouldBeTrue();
    }

    private IReadOnlyList<string> Kept => Directory.GetFiles(_beside, "*", SearchOption.AllDirectories);

    private string In(string path) => Path.Combine(_root, path);

    private DiskFileSystem Disk(string beside, string? root = null) =>
        new("disk", "A disk.", new LocalFileSystemClient(), new LibraryPathConfig(root ?? _root), new ArrivingFiles(beside, _clock));

    private static BlobPart Part(string path, string text, long offset = 0, bool last = false, bool overwrite = true) =>
        new(path, Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), offset, overwrite) { Transfer = "one", Last = last };

    private async Task<ToolErrorResult?> TakeAsync(BlobPart part) => Refused(await Disk(_beside).WriteBlobAsync(part, CancellationToken.None));

    private Task<ToolErrorResult?> SendAsync(string path, params string[] parts) => SendAsync(Disk(_beside), path, parts);

    private static async Task<ToolErrorResult?> SendAsync(DiskFileSystem disk, string path, params string[] parts)
    {
        await foreach (var part in BlobPart.OfAsync(
                           path, parts.Select(part => new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(part))).ToAsyncEnumerable(), true, true, CancellationToken.None))
        {
            if (Refused(await disk.WriteBlobAsync(part, CancellationToken.None)) is { } refused)
            {
                return refused;
            }
        }

        return null;
    }

    private static async Task<string> RunAsync(string program, params string[] arguments)
    {
        using var run = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var said = await run.StandardOutput.ReadToEndAsync();
        await run.WaitForExitAsync();
        run.ExitCode.ShouldBe(0);
        return said.Trim();
    }

    private static ToolErrorResult? Refused<T>(FsResult<T> result) where T : class => result is FsResult<T>.Err { Error: var error } ? error : null;
}