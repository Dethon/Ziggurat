using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;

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

    // What a command line OnCommand is asked about would do, by the mount it would be run on, handed the line as the exec
    // tool hands it one.
    public static async Task<FsResult<FsPreviewResult>> PreviewCommandAsync(
        IVirtualFileSystemRegistry registry, string path, string command, ConversationContext? caller, CancellationToken ct) =>
        registry.Resolve(path).TryGetValue(out var at, out var unresolved)
            ? await at.As(caller).Backend.PreviewAsync(
                new AskedCall(FileSystemOperations.Exec, at.RelativePath) { Command = BareAction.Parse(command)?.Command ?? command }, ct)
            : new FsResult<FsPreviewResult>.Err(unresolved);

    // What a change would do, by the mount of the first of these paths that is asked about.
    public static async Task<FsResult<FsPreviewResult>> PreviewChangeAsync(
        IVirtualFileSystemRegistry registry, IEnumerable<string> paths, Func<string, AskedCall> asked, ConversationContext? caller,
        CancellationToken ct) =>
        paths.FirstOrDefault(path => OnChange(registry, path)) is { } path && registry.Resolve(path).TryGetValue(out var at, out _)
            ? await at.As(caller).Backend.PreviewAsync(asked(at.RelativePath), ct)
            : FsPreviewResult.AsWritten("");

    private static (AskedEachTimePaths Mount, string At)? At(IVirtualFileSystemRegistry registry, string path) =>
        registry.Resolve(path).TryGetValue(out var resolved, out _)
        && ExecReach.MountAt(registry.GetMounts(), resolved.MountPoint)?.AskedEachTime is { } asked
            ? (asked, resolved.RelativePath)
            : null;
}