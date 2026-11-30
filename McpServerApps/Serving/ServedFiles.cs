using Domain.Apps;
using McpServerApps.Publishing;
using McpServerApps.Store;

namespace McpServerApps.Serving;

// What an origin serves at a page's path: one of the server's own files under /_app/, else the app's
// (a directory too), else nothing.
internal abstract record ServedFiles(AppManifest Manifest)
{
    // The path's segments, or null for one that tries to leave the root or reach git.
    public static IReadOnlyList<string>? Segments(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => s is "." or ".." || s.Contains('\\') || s.Any(char.IsControl)
                                 || s.Equals(".git", StringComparison.OrdinalIgnoreCase))
            ? null
            : segments;
    }

    // A path below the manifest's root, its segments already checked.
    public abstract Task<CommittedEntry?> EntryAsync(string relative, CancellationToken ct);

    // The bytes of the icon the manifest names, where this origin serves a file there.
    public async Task<byte[]?> IconDrawingAsync(CancellationToken ct) =>
        Manifest.Icon is { } icon && await EntryAsync(AppIcon.Relative(icon), ct) is CommittedEntry.File { Bytes: var bytes }
            ? bytes
            : null;

    // A file of the app's repository by its path from the repository's root, wherever the origin serves
    // (the instructions): its first limit bytes, or null for none there.
    public abstract Task<byte[]?> RepositoryFileAsync(string path, int limit, CancellationToken ct);

    // The outside code its pages may load (AppContentPolicy): a commit's as its publish recorded it, the
    // working tree's as a publish would find it now, so the check sees what publishing would serve.
    public abstract Task<PinnedCode> PinnedAsync(CancellationToken ct);

    // The origin's own spelling of a path a page named, when it serves a file there (one of the server's
    // own under /_app/, else the app's) or, asked for, a directory: never the page's spelling, whose
    // slashes are the page's to choose.
    public async Task<string?> ServedPathAsync(string path, bool directories, CancellationToken ct)
    {
        if (Segments(path) is not { } segments)
        {
            return null;
        }

        var canonical = "/" + string.Join('/', segments);
        if (AppOriginFiles.Paths.Contains(canonical))
        {
            return canonical;
        }

        return canonical.StartsWith(AppOriginFiles.Prefix, StringComparison.Ordinal) ? null
            : await EntryAsync(string.Join('/', segments), ct) switch
            {
                CommittedEntry.File => canonical,
                CommittedEntry.Directory when directories => canonical,
                _ => null
            };
    }
}

internal sealed record WorkingTreeFiles(AppManifest Manifest, AppRepository Repository) : ServedFiles(Manifest)
{
    private string Root => Path.Combine(Repository.WorkTree, Manifest.Root);

    public override Task<byte[]?> RepositoryFileAsync(string path, int limit, CancellationToken ct) =>
        Repository.TreeFileAsync(path, limit, ct);

    public override async Task<CommittedEntry?> EntryAsync(string relative, CancellationToken ct)
    {
        var full = Path.GetFullPath(Path.Combine(Root, relative));
        if (!full.StartsWith(Path.GetFullPath(Root), StringComparison.Ordinal))
        {
            return null;
        }

        // A link would serve whatever it points at, inside the app or not: the tree serves files.
        if (File.Exists(full) && new FileInfo(full).LinkTarget is null)
        {
            return new CommittedEntry.File(await File.ReadAllBytesAsync(full, ct));
        }

        return Directory.Exists(full) && new DirectoryInfo(full).LinkTarget is null ? new CommittedEntry.Directory() : null;
    }

    public override async Task<PinnedCode> PinnedAsync(CancellationToken ct) =>
        Directory.Exists(Root) ? (await OutsideCodePinning.CheckRootAsync(Root, ct)).Pinned : PinnedCode.None;
}

internal sealed record CommitFiles(AppManifest Manifest, AppRepository Repository, string Commit, PinnedCode Pinned)
    : ServedFiles(Manifest)
{
    public override Task<PinnedCode> PinnedAsync(CancellationToken ct) => Task.FromResult(Pinned);

    public override async Task<byte[]?> RepositoryFileAsync(string path, int limit, CancellationToken ct) =>
        await Repository.EntryAsync(Commit, path, ct) is CommittedEntry.File { Bytes: var bytes }
            ? bytes.Length > limit ? bytes[..limit] : bytes
            : null;

    public override Task<CommittedEntry?> EntryAsync(string relative, CancellationToken ct) =>
        Repository.EntryAsync(Commit, string.Join('/', new[] { Manifest.Root, relative }.Where(p => p.Length > 0)), ct);
}