using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;

namespace Infrastructure.Clients;

public class LocalFileSystemClient : IFileSystemClient
{
    public const string TrashFolderName = ".trash";

    // Overridable for the same reason the search's match timeout is: a test has to reach the bound
    // without building a tree the size of the shipped one.
    protected virtual int ScanBudget => DiskWalk.MaxEntriesScanned;

    // One lazy pass over the tree, matching each entry as it is found. The caller stops pulling
    // once it has all it will report, so a broad pattern over a large tree costs what the response
    // costs rather than what the tree does. Matching is the shared glob matcher every other mount
    // uses, so one pattern language covers them all; the entry's own directory flag answers the
    // dirs-only rule that used to need a second walk.
    public GlobWalk Glob(string basePath, string pattern, CancellationToken cancellationToken = default)
    {
        var dirsOnly = pattern.EndsWith('/');
        // Virtual paths are always '/'-separated, but a pattern relativized against the glob root
        // arrives in the platform's spelling; the matcher would read a '\' as a literal.
        var effectivePattern = (dirsOnly ? pattern.TrimEnd('/') : pattern).Replace('\\', '/');
        var matches = GlobRegex.CompileMatcher(effectivePattern);

        return new GlobWalk(walk => Walk(walk, basePath, pattern, matches, dirsOnly, cancellationToken));
    }

    private async IAsyncEnumerable<string> Walk(
        GlobWalk walk,
        string basePath,
        string pattern,
        Func<string, bool> matches,
        bool dirsOnly,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Nothing touches the disk until the caller pulls, and the first pull hands the walk to the
        // thread pool rather than opening a directory handle on the caller's stack.
        await Task.Yield();

        var budget = ScanBudget;
        var scanned = 0;
        using var entries = DiskWalk.Entries(basePath).GetEnumerator();
        while (entries.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = entries.Current;
            scanned++;
            walk.Record(scanned, budgetReached: false);

            var relative = Path.GetRelativePath(basePath, entry.Path).Replace('\\', '/');
            if ((!dirsOnly || entry.IsDirectory) && matches(relative))
            {
                yield return entry.IsDirectory ? entry.Path + "/" : entry.Path;
            }

            // The budget ends the walk wherever it is, however few matches it has. The reparse-point
            // skip is what keeps a tree finite; this stands behind it as an independent backstop,
            // and unlike that guard it is visible to the caller.
            //
            // A tree that ends exactly at the budget covered everything, so the flag asks whether
            // anything was left rather than assuming it. That question costs one entry, which is
            // read and not examined — the count says what was examined.
            if (scanned >= budget)
            {
                walk.Record(scanned, entries.MoveNext());
                yield break;
            }
        }

        // Asked only of a tree listed whole, which a transfer goes by: every other glob would pay a second walk, and one
        // that costs a stat an entry, for what it leaves out by design.
        if (pattern == DiskWalk.Everything)
        {
            walk.LeftOut([.. DiskWalk.Links(basePath)]);
        }
    }

    public Task RemoveDirectory(string path, CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }

        return Task.CompletedTask;
    }

    // The trash of whoever the process runs as. Overridable because a test's home is not the
    // machine's.
    protected virtual string TrashDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), TrashFolderName);

    public Task<string> MoveToTrash(string path, CancellationToken cancellationToken = default) =>
        MoveToTrashIn(path, TrashDirectory, cancellationToken);

    public Task<string> MoveToTrashIn(string path, string trashDirectory, CancellationToken cancellationToken = default)
    {
        if (!Path.Exists(path))
        {
            throw new FileNotFoundException($"Path not found: {path}");
        }

        var name = Path.GetFileName(path);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        var uniqueId = Guid.NewGuid().ToString("N")[..8];
        var trashPath = Path.Combine(trashDirectory, $"{timestamp}_{uniqueId}_{name}");

        CreateDestinationParentPath(trashPath);

        DiskTransfer.Relocate(path, trashPath);

        return Task.FromResult(trashPath);
    }

    private static void CreateDestinationParentPath(string destinationPath)
    {
        var parentPath = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrEmpty(parentPath) || Directory.Exists(parentPath) || File.Exists(parentPath))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(parentPath);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead |
                                  UnixFileMode.UserWrite |
                                  UnixFileMode.UserExecute |
                                  UnixFileMode.GroupRead |
                                  UnixFileMode.GroupWrite |
                                  UnixFileMode.GroupExecute |
                                  UnixFileMode.OtherRead |
                                  UnixFileMode.OtherExecute;
        Directory.CreateDirectory(parentPath, mode);
    }
}