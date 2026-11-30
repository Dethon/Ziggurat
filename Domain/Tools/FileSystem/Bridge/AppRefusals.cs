using Domain.Apps;
using Domain.DTOs;

namespace Domain.Tools.FileSystem.Bridge;

// What a read and a write refuse alike.
internal static class AppRefusals
{
    public static ToolErrorResult NoOperation(string operation) => ToolError.PermissionDenied(
        $"{operation} is neither a read nor a write a built app makes.",
        $"Read with one of: {string.Join(", ", AppCalls.Operations.Reads)}; write with one of: {string.Join(", ", AppCalls.Operations.Writes)}.");

    // A mount the app may use that is not there while a household server is offline is that server's, as
    // likely as not: which mount point a server publishes is known only once it is reached, so the call is
    // unavailable rather than missing, and worth asking again. Null where it is no such mount.
    public static ToolErrorResult? Unmounted(VfsCall call, string path, IReadOnlyList<string> offline, string again) =>
        call.MountPointOf(path) is null && offline.Count > 0
            ? CapabilityError.For(CapabilityState.Unavailable,
                $"{MountPointNamed(path)} is not mounted while the household's {string.Join(", ", offline)} {(offline.Count == 1 ? "is" : "are")} offline.",
                again)
            : null;

    // The mount point a path names, by its first segment, for a path nothing is mounted at.
    public static string MountPointNamed(string path) => "/" + path.Trim('/').Split('/')[0];
}