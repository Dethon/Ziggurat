using Domain.Contracts;
using Domain.DTOs;

namespace Domain.Tools.FileSystem;

// Which file tool calls a session's mounts ask their person about each time (AskedEachTimePaths). One judgment for the
// two who need it: the function the model calls, whose person is asked (AskedEachTime), and the bridge, which can ask
// nobody and refuses.
internal static class AskedEachTimeCalls
{
    // The tools that change what is at a path they name. An exec changes what its command does, which OnCommand judges.
    public static readonly IReadOnlySet<string> Changing = new HashSet<string>(StringComparer.Ordinal)
    {
        VfsTextCreateTool.Name, VfsTextEditTool.Name, VfsMoveTool.Name, VfsCopyTool.Name, VfsRemoveTool.Name
    };

    public static bool OnChange(IVirtualFileSystemRegistry registry, string path) =>
        At(registry, path) is var (mount, at) && mount.OnChange(at);

    // An action file by its own path.
    public static bool OnRun(IVirtualFileSystemRegistry registry, string path) =>
        At(registry, path) is var (mount, at) && mount.OnRun(at);

    // A command line on a directory, or on an action file, which every mount runs a line at as from the directory it is
    // in. `inSandbox`: any line but one action file run by itself goes to the sandbox, where the bridge refuses the
    // action. Without one the line goes to the mount as it is, and only the mount knows what it makes of it: asked
    // wherever it could mean such an action.
    public static bool OnCommand(IVirtualFileSystemRegistry registry, string path, string command, Func<string, bool> inSandbox)
    {
        IReadOnlyList<string> directories = [path, $"{path.TrimEnd('/')}/.."];
        return BareAction.Parse(command) is { } action
            ? directories.Any(directory => OnRun(registry, $"{directory.TrimEnd('/')}/{action.Name}"))
            : directories.Any(directory => At(registry, directory) is var (mount, at) && mount.HoldsRun(at)) && !inSandbox(path);
    }

    private static (AskedEachTimePaths Mount, string At)? At(IVirtualFileSystemRegistry registry, string path) =>
        registry.Resolve(path).TryGetValue(out var resolved, out _)
        && ExecReach.MountAt(registry.GetMounts(), resolved.MountPoint)?.AskedEachTime is { } asked
            ? (asked, resolved.RelativePath)
            : null;
}