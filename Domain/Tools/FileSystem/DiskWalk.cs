using System.IO.Enumeration;
using Domain.Tools.Files;

namespace Domain.Tools.FileSystem;

// The one recursive enumeration both disk walks run on — the glob's and the text search's. Entries
// carry whether they are a directory, so a single pass answers the dirs-only rule that used to need
// a second walk over the same tree, and each entry can be counted exactly once.
//
// Reparse points are skipped by explicit option, and that guard is load-bearing rather than
// defensive: a link pointing at its own ancestor is exactly what the sandbox mount's alias looks
// like, and without the skip the walk keeps returning plausible entries and simply never ends.
// AttributesToSkip is set explicitly because the default also skips hidden and system entries,
// which these walks have always included.
//
// What is still on its way to a mount is left out as well, wherever under the root it is kept.
public static class DiskWalk
{
    // What a walk over a disk root may cost, whatever the caller asked for. A mount whose root is a
    // container root has no natural end, so the bound is the walk's own rather than the pattern's:
    // fifty thousand entries enumerated, which a pattern excluding every candidate still cannot
    // exceed. These are constants, not settings — nothing deployment-specific decides them, so they
    // sit beside the response cap rather than in configuration, and a test lowers them by
    // overriding rather than by building a tree this size.
    public const int MaxEntriesScanned = 50_000;

    // The second cost a search has, and a different order of expense from enumerating a name:
    // opening and reading a file. A file pattern that excludes everything is bounded by the budget
    // above; one that excludes nothing is bounded by this. The glob never reads, so this is the
    // search's alone.
    public const int MaxFilesRead = 5_000;

    private static readonly EnumerationOptions _skipSymlinks = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    // The pattern that matches every entry, which a transfer lists its source by.
    public const string Everything = "**/*";

    public readonly record struct Entry(string Path, bool IsDirectory);

    public static IEnumerable<Entry> Entries(string root)
    {
        using var walk = new Walk(root);
        while (walk.MoveNext())
        {
            yield return walk.Current;
        }
    }

    // The links under the root, which the walk above leaves out. Told apart by a stat of each entry, so it is for a tree
    // already known to be small.
    public static IEnumerable<string> Links(string root) =>
        new FileSystemEnumerable<string>(
            root,
            (ref entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
        {
            ShouldIncludePredicate = (ref entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && !ArrivingFiles.IsOne(entry.FileName),
            ShouldRecursePredicate = (ref entry) => !entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && !ArrivingFiles.IsOne(entry.FileName)
        };

    // A directory under the root that stops answering mid-walk is left out, and the walk goes on. A
    // root that is a container's holds /proc, where a process ending while its directory is open
    // fails the next read (ESRCH or EINVAL, not the not-found the enumerator forgives by itself),
    // and one such process cost a glob from the sandbox's root its whole answer.
    //
    // The root's own entries are another matter: the bridge lists a directory by walking it, and a
    // listing that ended early while saying it was whole is one a command creates over a file by
    // (`.claude/rules/sandbox.md`). The enumerator reads the root to its end before it opens anything
    // beneath, so until that end an error is still the caller's, as is a root that is not there.
    private sealed class Walk(string root) : FileSystemEnumerator<Entry>(root, _skipSymlinks)
    {
        private bool _rootRead;

        protected override Entry TransformEntry(ref FileSystemEntry entry) => new(entry.ToFullPath(), entry.IsDirectory);

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry) => !ArrivingFiles.IsOne(entry.FileName);

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry) => !ArrivingFiles.IsOne(entry.FileName);

        protected override void OnDirectoryFinished(ReadOnlySpan<char> directory) => _rootRead = true;

        protected override bool ContinueOnError(int error) => _rootRead;
    }
}