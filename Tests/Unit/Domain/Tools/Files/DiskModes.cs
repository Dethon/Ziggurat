namespace Tests.Unit.Domain.Tools.Files;

// A path held to a mode for as long as something runs, so that what a test shuts its cleanup can open again.
internal static class DiskModes
{
    // By a privileged process, and on Windows, which has none.
    public static bool AreIgnored => OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess;

    public static async Task<T> WithAsync<T>(string path, UnixFileMode mode, Func<Task<T>> act)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var before = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode);
        try
        {
            return await act();
        }
        finally
        {
            File.SetUnixFileMode(path, before);
        }
    }
}