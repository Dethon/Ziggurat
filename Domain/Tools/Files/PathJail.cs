using System.Diagnostics.CodeAnalysis;

namespace Domain.Tools.Files;

// One decision about whether a path is inside a mount root, built once from the canonical root.
// A prefix counts as containment only when a separator follows it, so a sibling directory whose
// name merely extends the root's — /library-backup under /library — is outside. One comparison
// rule applies everywhere, replacing the three the hand-written copies had drifted into.
//
// The prefix check alone is lexical, and a symlink physically inside the root can point outside
// it — reading through one would serve foreign bytes. So containment also resolves every existing
// component (a leaf that does not exist yet is judged by where its parent physically lives) and
// holds the resolved path to the same prefix rule, against the root's own physical location.
public sealed class PathJail
{
    private const StringComparison Comparison = StringComparison.Ordinal;

    // As many as Linux itself follows on the way to one path.
    private const int MostLinks = 40;

    private readonly string _rootWithSeparator;
    private readonly Lazy<(string Root, string WithSeparator)> _physicalRoot;

    public PathJail(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        // A root that is itself the filesystem root already ends in a separator; appending another
        // would make every path under it look outside.
        _rootWithSeparator = WithSeparator(Root);
        // Resolved lazily so a jail can be built before its root directory exists, and resolved at
        // all so a root reached through a symlink still admits its own contents.
        _physicalRoot = new Lazy<(string, string)>(() =>
        {
            var physical = ResolvePhysical(Root);
            return (physical, WithSeparator(physical));
        });
    }

    public string Root { get; }

    // Without the root, which is the server's place and no path of the caller's.
    public const string DeniedMessage = "Access denied: the path leads outside this filesystem.";

    // What is still arriving is nobody's path yet, though it may be kept under the root.
    public bool Contains(string fullPath) => Landing(Path.TrimEndingDirectorySeparator(fullPath)) is not null;

    private string? Landing(string fullPath) =>
        IsUnder(fullPath, Root, _rootWithSeparator)
        && (fullPath.Equals(Root, Comparison) || HoldsEntry(fullPath))
        && LandingOf(fullPath) is { } physical
        && IsUnder(physical, _physicalRoot.Value.Root, _physicalRoot.Value.WithSeparator)
        && !ArrivingFiles.Holds(Path.GetRelativePath(Root, fullPath))
        && !ArrivingFiles.Holds(Path.GetRelativePath(_physicalRoot.Value.Root, physical))
            ? physical
            : null;

    // Where the path lands, whatever it is called: a link outside the root that points into it lands
    // inside. For a root that has to be kept from callers who reach it by another name.
    public bool PhysicallyContains(string fullPath) =>
        LandingOf(Path.TrimEndingDirectorySeparator(fullPath)) is { } physical &&
        IsUnder(physical, _physicalRoot.Value.Root, _physicalRoot.Value.WithSeparator);

    // Whether the path's own entry is in here, a link's wherever that leads: the link is what a move or a removal takes.
    public bool HoldsEntry(string fullPath) =>
        EntryAt(fullPath) is { } entry &&
        IsUnder(entry, _physicalRoot.Value.Root, _physicalRoot.Value.WithSeparator);

    // Where a path's own entry is: its directory resolved, and the last name not followed when it is a link, with a
    // separator after it or not. Null where that cannot be established.
    public static string? EntryAt(string fullPath)
    {
        var named = Path.TrimEndingDirectorySeparator(fullPath);
        return Path.GetDirectoryName(named) is { Length: > 0 } parent
            ? LandingOf(parent) is { } physical ? Path.Combine(physical, Path.GetFileName(named)) : null
            : named;
    }

    // Where what is at a path really is, or would be made, every link followed. Null where that cannot be established.
    //
    // A path whose physical location cannot be established — a symlink cycle has no final target,
    // and resolving one throws — is not a path this jail can vouch for, so it is outside. Callers
    // ask this before every operation and already answer "denied"; an exception here would come out
    // of a tool instead of the envelope the prompt promises.
    public static string? LandingOf(string fullPath)
    {
        try
        {
            return ResolvePhysical(fullPath);
        }
        catch (IOException)
        {
            return null;
        }
    }

    // The file or directory a path leads to, for what is asked of it: a link's own length is that of the path it holds,
    // and its times are when it was made.
    public static FileInfo FileAt(string fullPath) => new(LandingOf(fullPath) ?? fullPath);

    public static DirectoryInfo DirectoryAt(string fullPath) => new(LandingOf(fullPath) ?? fullPath);

    private static bool IsUnder(string fullPath, string root, string rootWithSeparator) =>
        fullPath.Equals(root, Comparison) || fullPath.StartsWith(rootWithSeparator, Comparison);

    private static string WithSeparator(string root) =>
        root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

    // The physical location of a path, found the way the disk finds it: a name at a time, each in the directory the
    // ones before it really led to, a link's own target walked the same way. Its `..` leaves the directory the link is
    // kept in, which is not what taking a name off the path's spelling gives. Components that do not exist (yet) are
    // carried through unchanged.
    private static string ResolvePhysical(string fullPath)
    {
        var at = Path.GetPathRoot(fullPath)!;
        var ahead = new Stack<string>(NamesFromLast(fullPath));
        for (var links = 0; ahead.TryPop(out var name);)
        {
            var entry = Path.Combine(at, name);
            if (name is "..")
            {
                at = Path.GetDirectoryName(at) ?? at;
            }
            else if (new FileInfo(entry).LinkTarget is not { } target)
            {
                at = entry;
            }
            else if (++links > MostLinks)
            {
                throw new IOException($"Too many links on the way to '{fullPath}'.");
            }
            else
            {
                at = Path.IsPathRooted(target) ? Path.GetPathRoot(TargetFrom(at, target))! : at;
                NamesFromLast(target).ForEach(ahead.Push);
            }
        }

        return at;
    }

    // What a link kept in a directory leads to, its `..` left to whoever follows it. On Windows it may be rooted and name
    // no drive, and is then on the link's.
    public static string TargetFrom(string directory, string target) =>
        Path.IsPathRooted(target) && !Path.IsPathFullyQualified(target)
            ? Path.Join(Path.GetPathRoot(directory), target)
            : Path.Combine(directory, target);

    private static List<string> NamesFromLast(string path) =>
    [
        .. path[Path.GetPathRoot(path)!.Length..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Where(name => name is not ".")
            .Reverse()
    ];

    // The resolution the disk tools share: an absolute path is taken as given, a relative one is
    // combined with the root, and '/' separators are accepted on any platform.
    public string Combine(string path)
    {
        var normalized = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(Root, normalized));
    }

    public bool TryResolve(string path, [NotNullWhen(true)] out string? fullPath)
    {
        var candidate = Combine(path);
        fullPath = Contains(candidate) ? candidate : null;
        return fullPath is not null;
    }

    // The place itself and not the way to it, for what is put there by more than one step: it is where the path was
    // judged to lead, whatever becomes of the links on it.
    public bool TryLand(string path, [NotNullWhen(true)] out string? landing) =>
        (landing = Landing(Path.TrimEndingDirectorySeparator(Combine(path)))) is not null;
}