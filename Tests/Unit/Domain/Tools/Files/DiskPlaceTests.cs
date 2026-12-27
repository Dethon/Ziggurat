using System.Diagnostics;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// What only the step itself shows: that of the last part, when the whole file is put in its place. A pipe holds it half-way
// there, since it is read as it is written. What a file sent in parts leaves on the disk is ArrivingFilesTests'.
public sealed class DiskPlaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("place-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [SkippableFact]
    public async Task TwoFilesPutInOnePlaceAtOnce_NeverMix_AndOneElsewhereWaitsForNeither()
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await File.WriteAllTextAsync(In("file.txt"), "old, and longer than what comes after it");
        await File.WriteAllTextAsync(In("whole"), "the second");
        await File.WriteAllTextAsync(In("other"), "another");
        Process.Start("mkfifo", In("halfway")).WaitForExit();
        await using var halfway = new FileStream(In("halfway"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
        halfway.Write("the first, "u8);

        var first = Put("halfway", "file.txt");
        await Eventually.Until(() => File.ReadAllText(In("file.txt")).StartsWith("the first, "), "the first to be half-way there");
        var second = Put("whole", "file.txt");
        await Eventually.Until(() => IsOverOrWaiting(second), "the second to have got as far as it can");
        var elsewhere = Put("other", "elsewhere.txt");
        await Eventually.Until(() => !elsewhere.IsAlive, "the one elsewhere to be there");
        halfway.Write("whole"u8);
        await halfway.DisposeAsync();
        first.Join();
        second.Join();

        (await File.ReadAllTextAsync(In("file.txt"))).ShouldBe("the second");
    }

    private static bool IsOverOrWaiting(Thread thread) => !thread.IsAlive || thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin);

    private string In(string path) => Path.Combine(_root, path);

    private Thread Put(string file, string place)
    {
        var putting = new Thread(() => new DiskPlace(new DiskEnd(In(place), place))
            .PlaceAsync(new BlobPart(place, "", Overwrite: true) { Transfer = "one", Last = true }, In(file), CancellationToken.None).Wait())
        { IsBackground = true };
        putting.Start();
        return putting;
    }
}