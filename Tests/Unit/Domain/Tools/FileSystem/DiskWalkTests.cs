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
    public void ADirectoryThatStopsAnsweringMidWalk_IsLeftOut_AndTheWalkGoesOn()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Needs /proc");
        using var child = Process.Start(new ProcessStartInfo("sleep", "1000"))!;
        try
        {
            var seen = DiskWalk.Entries($"/proc/{child.Id}/net")
                .Select((entry, index) =>
                {
                    if (index == 0)
                    {
                        child.Kill();
                        child.WaitForExit(TimeSpan.FromSeconds(30)).ShouldBeTrue();
                    }

                    return entry;
                })
                .ToList();

            seen.ShouldNotBeEmpty();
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