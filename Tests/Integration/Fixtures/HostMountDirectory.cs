namespace Tests.Integration.Fixtures;

// A host directory for a container to bind-mount. Docker Desktop on WSL stages every bind mount under
// /mnt/wsl/docker-desktop-bind-mounts by its source path and never takes the staging down, so a fresh
// temp directory per test left a mount behind for good — dozens a run, and every mount in that table
// is rescanned by systemd on each container start, so the whole suite ran slower by the day. A path
// it has seen before reuses its staging, so these are a few stable directories per name, each claimed
// across test processes by a lock file (as PortClaims claims ports) and emptied for its next holder.
// The directory itself is never deleted: one made again is another inode, which the old staging no
// longer shows the container.
//
// They live in the user's cache, not in /tmp. A reboot empties /tmp, and Docker Desktop, starting again,
// makes every source path it remembers that is missing — as root — so the first run after a reboot
// found its mount root root's and every claim refused (112 failures, every container test at once).
public sealed class HostMountDirectory : IDisposable
{
    private static readonly string _machineRoot = System.IO.Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } cache
            ? cache
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"),
        "ziggurat-test-mounts");

    private readonly FileStream _claim;

    private HostMountDirectory(string path, FileStream claim) => (Path, _claim) = (path, claim);

    public string Path { get; }

    public static HostMountDirectory Claim(string name) => Claim(name, _machineRoot);

    // A slot whose leftovers cannot be removed (a container wrote them as another user) is passed over
    // rather than handed out with somebody else's files in it.
    internal static HostMountDirectory Claim(string name, string root)
    {
        Directory.CreateDirectory(root);
        for (var slot = 0; ; slot++)
        {
            var path = System.IO.Path.Combine(root, $"{name}-{slot}");
            FileStream claim;
            try
            {
                claim = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                continue;
            }

            Directory.CreateDirectory(path);
            if (TryEmpty(path))
            {
                return new HostMountDirectory(path, claim);
            }

            claim.Dispose();
        }
    }

    // A container that wrote its mount as root (Home Assistant does) leaves files this process cannot
    // remove, and a slot that cannot be emptied is passed over for good. One more run of the same image,
    // as root, empties it — on the same path, so no new staging mount. Run once the writer has stopped:
    // a running one writes again. A teardown that cannot reach Docker fails nothing; the slot is passed
    // over next time instead.
    //
    // The directory itself is handed back too: the sandbox takes its workspaces' root for a user of its
    // own, mode 300, and a root this process cannot list is one it cannot empty either.
    public async Task<bool> TryEmptyAsRootAsync(string image)
    {
        try
        {
            await using var cleaner = TestContainers.Container(image, "mount-cleanup")
                .WithEntrypoint("sh", "-c", $"rm -rf /m/..?* /m/.[!.]* /m/*; chown {geteuid()}:{getegid()} /m && chmod 755 /m")
                .WithCreateParameterModifier(create => create.User = "0:0")
                .WithBindMount(Path, "/m")
                .WithWaitStrategy(TestContainers.OneShot())
                .Build();
            await cleaner.StartPatientlyAsync();
            return true;
        }
        catch (Exception ex)
        {
            // Said, since a false alone never told why: under a loaded Docker this failed once in a
            // full run and nothing recorded what the container or the daemon had answered.
            Console.Error.WriteLine($"[mount] {Path} was not emptied through {image}: {ex}");
            return false;
        }
    }

    public void Dispose()
    {
        TryEmpty(Path);
        _claim.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern uint geteuid();

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern uint getegid();

    private static bool TryEmpty(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            foreach (var file in directory.EnumerateFiles())
            {
                file.Delete();
            }

            foreach (var child in directory.EnumerateDirectories())
            {
                child.Delete(recursive: true);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}