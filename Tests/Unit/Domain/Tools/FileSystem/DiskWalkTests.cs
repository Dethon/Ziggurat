using System.Diagnostics;
using Domain.Tools.FileSystem;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

public class DiskWalkTests
{
    // The sandbox mount's root is a container's, /proc included: a process that ends while a walk
    // is inside its directory makes the next read fail (EINVAL here, ESRCH from other entries), and
    // a glob from the root answered an error instead of what it found.
    [SkippableFact]
    public void ADirectoryUnderTheRootThatStopsAnsweringMidWalk_IsLeftOut_AndTheWalkGoesOn()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Needs /proc");

        var seen = WalkEndingTheProcessAt(pid => $"/proc/{pid}", entry => entry.Path.Contains("/net/"));

        seen.ShouldContain(entry => entry.Path.Contains("/net/"));
    }

    // What the bridge calls a directory's listing is this walk's entries at the root, and nothing says
    // a walk ended early: one that lost its root part-way must fail, not pass for the whole of it.
    [SkippableFact]
    public void TheRootItselfStoppingMidWalk_IsStillAnError()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Needs /proc");

        Should.Throw<IOException>(() => WalkEndingTheProcessAt(pid => $"/proc/{pid}/net", _ => true));
    }

    private static List<DiskWalk.Entry> WalkEndingTheProcessAt(Func<int, string> root, Func<DiskWalk.Entry, bool> at)
    {
        using var child = Process.Start(new ProcessStartInfo("sleep", "1000"))!;
        try
        {
            return DiskWalk.Entries(root(child.Id))
                .Select(entry =>
                {
                    if (!child.HasExited && at(entry))
                    {
                        child.Kill();
                        child.WaitForExit(TimeSpan.FromSeconds(30)).ShouldBeTrue();
                    }

                    return entry;
                })
                .ToList();
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }
    }

    [Fact]
    public void ARootThatIsNotThere_IsStillAnError()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-such-{Guid.NewGuid():N}");

        Should.Throw<DirectoryNotFoundException>(() => DiskWalk.Entries(missing).ToList());
    }
}