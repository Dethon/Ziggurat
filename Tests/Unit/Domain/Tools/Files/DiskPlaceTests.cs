using System.Diagnostics;
using System.Text;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// What only the step itself shows: that of the last part, when the whole file is put in its place. A pipe holds it half-way
// there, since it is read as it is written. What a file sent in parts leaves on the disk is ArrivingFilesTests'.
public sealed class DiskPlaceTests : IDisposable
{
    private const string Old = "old, and longer than what comes after it";

    private readonly string _root = Directory.CreateTempSubdirectory("place-").FullName;

    // Its timers run as they fall due, on the thread that moves it.
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    public DiskPlaceTests()
    {
        Directory.CreateDirectory(In("place"));
        Directory.CreateDirectory(Path.GetDirectoryName(Kept("file"))!);
    }

    public void Dispose() => Directory.Delete(_root, true);

    [SkippableFact]
    public async Task TwoFilesPutInOnePlaceAtOnce_NeverMix_AndOneElsewhereWaitsForNeither()
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await File.WriteAllTextAsync(In("place/file.txt"), Old);
        await File.WriteAllTextAsync(Kept("whole"), "the second");
        await File.WriteAllTextAsync(Kept("other"), "another");

        await using var pipe = Pipe("halfway");
        var first = Put("halfway", "place/file.txt");
        pipe.Write("the first, "u8);
        await Eventually.Until(() => File.ReadAllText(In("place/file.txt")).StartsWith("the first, "), "the first to be half-way there");
        var second = Put("whole", "place/file.txt");
        await Eventually.Until(() => !second.IsAlive || second.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
            "the second to have got as far as it can");
        var elsewhere = Put("other", "place/elsewhere.txt");
        await Eventually.Until(() => !elsewhere.IsAlive, "the one elsewhere to be there");
        pipe.Write("whole"u8);
        await pipe.DisposeAsync();
        first.Join();
        second.Join();

        (await File.ReadAllTextAsync(In("place/file.txt"))).ShouldBe("the second");
    }

    // Several servers may keep their files in one place, and each looks through it as it starts and by the hour: what one
    // of them is at just then is none of the others' to undo.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFilePutInItsPlace_WhileOthersLookForWhatIsHalfWritten_IsPut(bool there)
    {
        using var over = new CancellationTokenSource();
        var kept = Path.GetDirectoryName(Kept("file"))!;
        var looking = Task.Factory.StartNew(() =>
        {
            while (!over.IsCancellationRequested)
            {
                WholeFile.UndoHalves(Directory.GetFiles(kept));
            }
        }, TaskCreationOptions.LongRunning);

        try
        {
            foreach (var name in Enumerable.Range(0, 2000).Select(n => $"{n}"))
            {
                await File.WriteAllTextAsync(Kept(name), name);
                if (there)
                {
                    await File.WriteAllTextAsync(In("place/file.txt"), Old);
                }

                WholeFile.Put(Kept(name), In(there ? "place/file.txt" : $"place/{name}"), overwrite: true);

                (await File.ReadAllTextAsync(In(there ? "place/file.txt" : $"place/{name}"))).ShouldBe(name);
                File.Delete(Kept(name));
            }
        }
        finally
        {
            await over.CancelAsync();
            await looking;
        }
    }

    // Its reader takes whatever opens it and closes it for all there is to come.
    [SkippableTheory]
    [InlineData("one two")]
    [InlineData("one ", "two")]
    public async Task APipe_IsGivenTheWholeFileAtOnce(params string[] parts)
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await RunAsync("mkfifo", In("place/pipe"));
        var arriving = new ArrivingFiles(In("kept"), _clock);
        var place = new DiskPlace(new DiskEnd(In("place/pipe"), "pipe"));
        var read = Task.Factory.StartNew(() => File.ReadAllText(In("place/pipe")), TaskCreationOptions.LongRunning);

        var sent = Task.Factory.StartNew(() => parts.Index().Select(part => arriving.TakeAsync(
            new BlobPart("pipe", Convert.ToBase64String(Encoding.UTF8.GetBytes(part.Item)), parts.Take(part.Index).Sum(before => before.Length), Overwrite: true)
            {
                Transfer = "one",
                Last = part.Index == parts.Length - 1
            }, place, CancellationToken.None).Result).ToList(), TaskCreationOptions.LongRunning);
        try
        {
            (await read).ShouldBe("one two");
        }
        finally
        {
            // Lets go of one still waiting for a reader.
            await using var end = new FileStream(In("place/pipe"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
            await sent;
        }

        (await sent).ForEach(taken => taken.ShouldBeOk());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerKilledHalfway_LeavesNothingOfIt_OnceTheNextStarts(bool there)
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await KilledHalfwayAsync(there);

        _ = new ArrivingFiles(In("kept"), _clock);

        Placed.ShouldBe(there ? [$"file.txt={Old}"] : []);
        Directory.GetFiles(Path.GetDirectoryName(Kept("file"))!).ShouldBe([Kept("halfway")]);
    }

    [Fact]
    public void AServerKilledBeforeItSaidWhatItWrites_LeavesNothingToUndo()
    {
        File.WriteAllText(Kept("halfway"), "whole");
        File.WriteAllText(Kept("halfway.before"), Old);
        File.WriteAllText(Kept("halfway.halfway"), "");

        _ = new ArrivingFiles(In("kept"), _clock);

        Directory.GetFiles(Path.GetDirectoryName(Kept("file"))!).ShouldBe([Kept("halfway")]);
    }

    // The place was judged when the file was sent; where a link that came since leads was not.
    [SkippableTheory]
    [InlineData("place/file.txt")]
    [InlineData("place")]
    public async Task AFileLeftHalfway_ThatALinkLeadsToSince_IsLeftAsItIs(string moved)
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await KilledHalfwayAsync(there: true);
        var half = await File.ReadAllTextAsync(In("place/file.txt"));
        Directory.Move(In(moved), In("outside"));
        File.CreateSymbolicLink(In(moved), In("outside"));

        _ = new ArrivingFiles(In("kept"), _clock);

        (await File.ReadAllTextAsync(In("place/file.txt"))).ShouldBe(half);
        Directory.GetFiles(Path.GetDirectoryName(Kept("file"))!).ShouldBe([Kept("halfway")]);
    }

    // What is put back may be a film: neither the start of the server nor another file on its way waits for it. A pipe is
    // the old content here, which is read as it is written.
    [SkippableFact]
    public async Task WhileAFileIsPutBack_TheServerStartsAndTakesOthers()
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await KilledHalfwayAsync(there: true);
        File.Delete(Kept("halfway.before"));
        await using var pipe = Pipe("halfway.before");

        var started = Task.Run(() => new ArrivingFiles(In("kept"), TimeProvider.System));
        pipe.Write("old, "u8);
        await Eventually.Until(() => File.ReadAllText(In("place/file.txt")).StartsWith("old, "), "the old content to be on its way back");
        try
        {
            await Eventually.Until(() => started.IsCompleted, "the server to start");
            var taken = Task.Run(async () => await (await started).TakeAsync(
                new BlobPart("other.txt", "b25l") { Transfer = "one", Last = true }, new DiskPlace(new DiskEnd(In("place/other.txt"), "other.txt")), CancellationToken.None));
            await Eventually.Until(() => taken.IsCompleted, "another file to be taken");
            (await taken).ShouldBeOk();
        }
        finally
        {
            pipe.Write("and longer than what comes after it"u8);
            await pipe.DisposeAsync();
        }

        await Eventually.Until(() => Placed.Contains($"file.txt={Old}"), "the old content to be back");
    }

    // Emptied, trimmed, mended with something of both, sent again, or cut where the mark was left in: whoever did it has the
    // last word, and no trace is kept of the rest.
    [SkippableTheory]
    [InlineData("")]
    [InlineData("the first, ")]
    [InlineData("the  and longer than what comes after it")]
    [InlineData("the first, whole")]
    [InlineData(null)]
    public async Task AFileLeftHalfway_AndChangedSince_IsLeftAsItIs(string? since)
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await KilledHalfwayAsync(there: true);
        since ??= (await File.ReadAllTextAsync(In("place/file.txt")))["the first, ".Length..];
        await File.WriteAllTextAsync(In("place/file.txt"), since);

        _ = new ArrivingFiles(In("kept"), _clock);

        Placed.ShouldBe([$"file.txt={since}"]);
        Directory.GetFiles(Path.GetDirectoryName(Kept("file"))!).ShouldBe([Kept("halfway")]);
    }

    // Where a mount's own directory takes nothing of the server's its files are kept with what is temporary, and the next
    // one looks there before it has anything to keep.
    [SkippableFact]
    public async Task AServerKilledHalfway_ThatKeptItsFilesElsewhere_LeavesNothingOfItEither()
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        var name = $"place-{Guid.NewGuid():N}";
        await KilledHalfwayAsync(there: true, name);
        var aside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"{ArrivingFiles.Name}-{Environment.UserName}")).FullName;
        Directory.GetFiles(Path.GetDirectoryName(Kept("file"))!).ToList()
            .ForEach(file => File.Move(file, Path.Combine(aside, Path.GetFileName(file))));

        _ = new ArrivingFiles(In("kept"), _clock);

        File.Delete(Path.Combine(aside, name));
        Placed.ShouldBe([$"file.txt={Old}"]);
    }

    // A disk somebody unplugged takes what was there before once it is back, and gives up a half new file as well.
    [SkippableTheory]
    [InlineData(true, 6)]
    [InlineData(false, 6)]
    [InlineData(true, 8)]
    public async Task AServerKilledHalfway_WhoseDiskIsAway_KeepsWhatWasThereForAWeek(bool there, int days)
    {
        Skip.If(OperatingSystem.IsWindows(), "No pipes");
        await KilledHalfwayAsync(there);
        var half = Placed;
        Directory.Move(In("place"), In("away"));
        _ = new ArrivingFiles(In("kept"), _clock);
        _clock.Advance(TimeSpan.FromDays(days));

        Directory.Move(In("away"), In("place"));
        _clock.Advance(TimeSpan.FromHours(1));

        Placed.ShouldBe(days > 7 ? half : there ? [$"file.txt={Old}"] : []);
        Directory.GetFiles(Path.GetDirectoryName(Kept("file"))!).ShouldBeEmpty();
    }

    // The disk as it is at that moment, which is what the next server finds. While the one that writes is still at work,
    // another of the same person's that starts leaves it to it.
    private async Task KilledHalfwayAsync(bool there, string file = "halfway")
    {
        if (there)
        {
            await File.WriteAllTextAsync(In("place/file.txt"), Old);
        }

        await using var pipe = Pipe(file);
        var first = Put(file, "place/file.txt");
        pipe.Write("the first, "u8);
        await Eventually.Until(
            () => there ? File.ReadAllText(In("place/file.txt")).StartsWith("the first, ") : Directory.GetFiles(In("place")).Length > 0,
            "the file to be half-way there");
        // By a program that knows nothing of .NET's locks.
        await RunAsync("cp", "-a", In("place"), In("place.then"));
        await RunAsync("cp", "-a", In("kept"), In("kept.then"));

        _ = new ArrivingFiles(In("kept"), _clock);
        pipe.Write("whole"u8);
        await pipe.DisposeAsync();
        first.Join();
        (await File.ReadAllTextAsync(In("place/file.txt"))).ShouldBe("the first, whole");

        Directory.Delete(In("place"), true);
        Directory.Delete(In("kept"), true);
        Directory.Move(In("place.then"), In("place"));
        Directory.Move(In("kept.then"), In("kept"));
        File.Delete(Kept(file));
        await File.WriteAllTextAsync(Kept(file), "the first, whole");
    }

    private IReadOnlyList<string> Placed =>
        [.. Directory.GetFiles(In("place")).Select(file => $"{Path.GetFileName(file)}={File.ReadAllText(file)}")];

    private string In(string path) => Path.Combine(_root, path);

    private string Kept(string file) => In($"kept/{ArrivingFiles.Name}/{file}");

    // Open at both ends, so that neither waits for the other to be.
    private FileStream Pipe(string file)
    {
        RunAsync("mkfifo", Kept(file)).Wait();
        return new FileStream(Kept(file), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
    }

    private static async Task RunAsync(string program, params string[] arguments)
    {
        using var run = Process.Start(program, arguments);
        await run.WaitForExitAsync();
        run.ExitCode.ShouldBe(0);
    }

    private Thread Put(string file, string place)
    {
        var putting = new Thread(() => new DiskPlace(new DiskEnd(In(place), place))
            .PlaceAsync(new BlobPart(place, "", Overwrite: true) { Transfer = "one", Last = true }, Kept(file), CancellationToken.None).Wait())
        { IsBackground = true };
        putting.Start();
        return putting;
    }
}