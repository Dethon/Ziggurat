using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Infrastructure.Clients.Video;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Infrastructure.Clients.Video;

public class ReadGateTests
{
    // A scratch directory left undeletable (a read-only folder in it) costs a warning, never the read's answer.
    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task AScratchDirectoryThatCannotBeDeleted_LeavesTheReadsAnswer()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix permissions");
        Skip.If(Environment.UserName == "root", "root deletes through any permission");
        string? locked = null;

        try
        {
            var answer = await new ReadGate(1).RunAsync(
                "video", 30, Bytes(),
                (_, work, _) =>
                {
                    locked = Path.Combine(work, "locked");
                    Directory.CreateDirectory(locked);
                    File.WriteAllText(Path.Combine(locked, "left"), "x");
                    File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    return Task.FromResult("read");
                },
                reason => reason, NullLogger.Instance, CancellationToken.None);

            answer.ShouldBe("read");
        }
        finally
        {
            if (locked is not null && Directory.Exists(locked))
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(Path.GetDirectoryName(locked)!, recursive: true);
            }
        }
    }

    // A pull its caller stops (file_read's ceiling) fails the read before the reader runs: it is not
    // the scratch disk's failure, so it is not turned into "this host cannot read".
    [Fact]
    public async Task APullThatFails_ReachesTheCaller_AndTheReaderNeverRuns()
    {
        var ran = false;

        await Should.ThrowAsync<InvalidDataException>(() => new ReadGate(1).RunAsync(
            "video", 30, Failing(),
            (_, _, _) =>
            {
                ran = true;
                return Task.FromResult("read");
            },
            reason => reason, NullLogger.Instance, CancellationToken.None));

        ran.ShouldBeFalse();
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Failing([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return new byte[] { 1 };
        throw new InvalidDataException("past the ceiling");
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Bytes([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return new byte[] { 1, 2, 3 };
    }
}