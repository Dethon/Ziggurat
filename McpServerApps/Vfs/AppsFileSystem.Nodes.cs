using Domain.Tools.Files;
using McpServerApps.Checks;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

public sealed partial class AppsFileSystem
{
    private async Task<IReadOnlyList<(BuiltApp App, ListedPath Path)>> ListingAsync(IReadOnlyList<BuiltApp> apps, CancellationToken ct) =>
    [
        .. (await Task.WhenAll(apps.Select(async app => (App: app, Files: await copies.SeenByAsync(app, _workspace!, ct)))))
            .SelectMany(seen => Listing(seen.App, seen.Files).Select(path => (seen.App, path)))
    ];

    private IReadOnlyList<ListedPath> Listing(BuiltApp app, WorkingFiles files)
    {
        var tree = files.Repository.WorkTree;
        var errors = store.ErrorsFile(app);
        var latest = files.LatestCheck;
        var latestPath = $"{app.Slug}/{ChecksOutput}/{AppChecks.LatestDirectory}";
        return
        [
            new ListedPath(app.Slug, tree, IsDirectory: true),
            .. AppActions.Actions.Select(action => new ListedPath($"{app.Slug}/{action}", "", IsDirectory: false)),
            .. Entries(app.Slug, tree),
            .. File.Exists(errors) ? [new ListedPath($"{app.Slug}/{ErrorsOutput}", errors, IsDirectory: false)] : Array.Empty<ListedPath>(),
            .. Directory.Exists(latest)
                ? [
                    new ListedPath($"{app.Slug}/{ChecksOutput}", files.ChecksDirectory, IsDirectory: true),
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
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().Where(entry => entry.Name != ".git" && !ArrivingFiles.IsOne(entry.Name)))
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

    // Path is mount-relative, no leading slash; Full is "" for an action file, kept nowhere.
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

        if (segments.Any(s => ArrivingFiles.IsOne(s)))
        {
            return new AppNode.Invalid($"No name in /apps begins with {ArrivingFiles.Name}: the server keeps it for files on their way.");
        }

        var relative = string.Join('/', segments[1..]);
        var app = (await store.ListAsync(_author!.TenantId, _author, ct)).FirstOrDefault(a => a.Slug == segments[0]);
        return (app, segments) switch
        {
            (null, _) => new AppNode.Missing(segments[0], relative),
            (_, [_]) => new AppNode.AppDirectory(app),
            (_, [_, var action]) when AppActions.Actions.Contains(action) => new AppNode.Action(app, action),
            _ => EntryIn(await copies.SeenByAsync(app, _workspace!, ct), app, relative)
        };
    }

    private AppNode.Entry EntryIn(WorkingFiles files, AppNode.Entry met) => EntryIn(files, met.App, met.Relative);

    // Where a path of the app's is kept, seen through one set of its working files. The checks' output and the errors are
    // the server's, beside the tree: a write there is refused as a reserved name's.
    private AppNode.Entry EntryIn(WorkingFiles files, BuiltApp app, string relative) => relative.Split('/', 2) switch
    {
        [ChecksOutput, .. var inside] => new AppNode.Entry(app, relative, Path.Combine([files.ChecksDirectory, .. inside]), files.ChecksDirectory),
        [ErrorsOutput] => new AppNode.Entry(app, relative, store.ErrorsFile(app), Path.GetDirectoryName(store.ErrorsFile(app))!),
        _ => new AppNode.Entry(app, relative, Path.Combine(files.Repository.WorkTree, relative), files.Repository.WorkTree)
    };

    private abstract record AppNode
    {
        public sealed record Root : AppNode;

        public sealed record AppDirectory(BuiltApp App) : AppNode;

        public sealed record Action(BuiltApp App, string Name) : AppNode;

        // Full is where it is kept, under Base: the working tree, or the checks' own directory.
        public sealed record Entry(BuiltApp App, string Relative, string Full, string Base) : AppNode;

        public sealed record Missing(string Slug, string Relative) : AppNode;

        public sealed record Invalid(string Reason) : AppNode;
    }
}