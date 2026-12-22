using Shouldly;

namespace Tests.Integration.Fixtures;

// A container that writes its mount as root leaves files this process cannot remove, and a slot that
// cannot be emptied is never handed out again. One more run of the same image, as root, empties it.
public class HostMountDirectoryAsRootTests
{
    private const string Image = "redis/redis-stack-server:latest";

    // Empty is what lets the slot be handed out again; which slot a later claim gets is a race with
    // whatever other test process is claiming the same name, so it is not asserted.
    [Fact]
    public async Task AMountARootContainerWroteIn_IsEmptiedThroughItsImage()
    {
        // A fixed name: a fresh one per run would be the leak this guards against.
        using var mount = HostMountDirectory.Claim("as-root-test");
        await RunAsRootAsync(mount.Path, "mkdir -p /m/.storage/deep && echo x > /m/.storage/deep/f && echo y > /m/top");

        (await mount.TryEmptyAsRootAsync(Image)).ShouldBeTrue();

        Directory.EnumerateFileSystemEntries(mount.Path).ShouldBeEmpty();
    }

    // The sandbox keeps its workspaces' root to itself (another user's, mode 300), which this process
    // cannot even list: emptied alone, the slot was still passed over, a new one and its staging mount
    // every run (371 of them by the time it was counted). Handed back, it is the claimer's again.
    [Fact]
    public async Task AMountWhoseRootAContainerTookForItself_IsHandedBack()
    {
        using var mount = HostMountDirectory.Claim("as-root-test");
        await RunAsRootAsync(mount.Path, "echo x > /m/kept && chown 12345:0 /m && chmod 300 /m");
        Should.Throw<UnauthorizedAccessException>(() => Directory.EnumerateFileSystemEntries(mount.Path).ToList());

        (await mount.TryEmptyAsRootAsync(Image)).ShouldBeTrue();

        Directory.EnumerateFileSystemEntries(mount.Path).ShouldBeEmpty();
        File.WriteAllText(Path.Combine(mount.Path, "mine"), "written by the claimer again");
    }

    private static async Task RunAsRootAsync(string path, string script)
    {
        await using var writer = TestContainers.Container(Image, "mount-writer")
            .WithEntrypoint("sh", "-c", script)
            .WithBindMount(path, "/m")
            .WithWaitStrategy(TestContainers.OneShot())
            .Build();
        await writer.StartPatientlyAsync();
    }
}