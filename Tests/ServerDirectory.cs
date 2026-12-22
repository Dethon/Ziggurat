namespace Tests;

// Where the servers run in this process keep their databases and files: in memory where the machine offers it.
// SQLite syncs every commit to the disk, and with fifty servers at it the tests waited for the one disk they
// share while half the cores were idle. None of it is wanted once its test has ended.
//
// Not for a directory a container mounts, which Docker has to find on the disk (HostMountDirectory).
internal static class ServerDirectory
{
    private const string InMemory = "/dev/shm";

    private static readonly string _root = Directory.Exists(InMemory) ? InMemory : Path.GetTempPath();

    // A path nothing has yet, and nothing is made there.
    public static string New(string kind) => Path.Combine(_root, "ziggurat-tests", kind, Guid.NewGuid().ToString("N"));
}