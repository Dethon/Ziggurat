using McpServerApps.Checks;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

// What a mount path is (AppNode) and every path an app lists.
public sealed partial class AppsFileSystem
{
    // The app's directory, its action files, its working tree (never a .git anywhere in it), its runtime errors
    // and what its last check saw.
    private IReadOnlyList<ListedPath> Listing(BuiltApp app)
    {
        var tree = store.Repository(app).WorkTree;
        var errors = store.ErrorsFile(app);
        var checksDirectory = store.ChecksDirectory(app);
        var latest = Path.Combine(checksDirectory, AppChecks.LatestDirectory);
        var latestPath = $"{app.Slug}/{ChecksOutput}/{AppChecks.LatestDirectory}";
        return
        [
            new ListedPath(app.Slug, tree, IsDirectory: true),
            .. AppActions.Actions.Select(action => new ListedPath($"{app.Slug}/{action}", "", IsDirectory: false)),
            .. Entries(app.Slug, tree),
            .. File.Exists(errors) ? [new ListedPath($"{app.Slug}/{ErrorsOutput}", errors, IsDirectory: false)] : Array.Empty<ListedPath>(),
            .. Directory.Exists(latest)
                ? [
                    new ListedPath($"{app.Slug}/{ChecksOutput}", checksDirectory, IsDirectory: true),
                    new ListedPath(latestPath, latest, IsDirectory: true),
                    .. Entries(latestPath, latest)
                ]
                : Array.Empty<ListedPath>()
        ];
    }

    // A walk that never descends into a .git, so a filter over a flat enumeration would not do.
    private static IEnumerable<ListedPath> Entries(string prefix, string tree)
    {
        var pending = new Stack<string>([tree]);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().Where(entry => entry.Name != ".git"))
            {
                var isDirectory = entry is DirectoryInfo;
                if (isDirectory)
                {
                    pending.Push(entry.FullName);
                }

                yield return new ListedPath(
                    $"{prefix}/{Path.GetRelativePath(tree, entry.FullName).Replace('\\', '/')}", entry.FullName, isDirectory);
            }
        }
    }

    // A path the mount lists (mount-relative, no leading slash) and where it is kept on disk ("" for an
    // action file, which is kept nowhere).
    private sealed record ListedPath(string Path, string Full, bool IsDirectory);

    private async Task<AppNode> ResolveAsync(string path, CancellationToken ct)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return new AppNode.Root();
        }

        if (segments.Any(s => s is "." or ".."))
        {
            return new AppNode.Invalid("A path in /apps never climbs with . or ..");
        }

        var relative = string.Join('/', segments[1..]);
        var app = (await store.ListAsync(_author!.TenantId, _author, ct)).FirstOrDefault(a => a.Slug == segments[0]);
        return (app, segments) switch
        {
            (null, _) => new AppNode.Missing(segments[0], relative),
            (_, [_]) => new AppNode.AppDirectory(app),
            (_, [_, var action]) when AppActions.Actions.Contains(action) => new AppNode.Action(app, action),
            // What the server keeps beside the tree, shown where the agent looks for it: every write there is
            // refused as a reserved name's.
            (_, [_, ChecksOutput, ..]) => new AppNode.Entry(app, relative,
                Path.Combine([store.ChecksDirectory(app), .. segments[2..]]), store.ChecksDirectory(app)),
            (_, [_, ErrorsOutput]) => new AppNode.Entry(app, relative, store.ErrorsFile(app), Path.GetDirectoryName(store.ErrorsFile(app))!),
            _ => new AppNode.Entry(app, relative, Path.Combine(store.Repository(app).WorkTree, relative), store.Repository(app).WorkTree)
        };
    }

    private abstract record AppNode
    {
        public sealed record Root : AppNode;

        public sealed record AppDirectory(BuiltApp App) : AppNode;

        public sealed record Action(BuiltApp App, string Name) : AppNode;

        // Full is where it is kept, under Base: the working tree, or the checks' own directory.
        public sealed record Entry(BuiltApp App, string Relative, string Full, string Base) : AppNode;

        // A slug the person has no app by, with what was asked under it.
        public sealed record Missing(string Slug, string Relative) : AppNode;

        public sealed record Invalid(string Reason) : AppNode;
    }
}