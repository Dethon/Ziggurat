using System.Text.RegularExpressions;
using Domain.Channels;

namespace Domain.Tools.Files;

// The directories the sandbox keeps, as the container names them: the home every conversation
// shares, and two each conversation has its own of under a name everybody uses. `Workspace` and
// `Tmp` are those names; `Workspaces` and `Tmps` are where they are really kept, one directory per
// conversation key.
public sealed record SandboxDirectories(string Home, string Workspace, string Workspaces, string Tmp, string Tmps);

// Everything one conversation has its own of, as the server's file tools reach it: its workspace,
// which a fire shares with the conversation that wrote its schedule or watch, and its /tmp, which
// is its session's and so the fire's own. One answer for all of them, since a path is judged
// against every one: a link in the workspace may lead into another's /tmp.
public sealed class ConversationDirectories
{
    private readonly ConversationDirectory[] _all;

    public ConversationDirectories(PathJail root, SandboxDirectories directories, CommandSession session)
    {
        Workspace = new ConversationDirectory(root, directories.Workspace, directories.Workspaces, session.Workspace);
        Tmp = new ConversationDirectory(root, directories.Tmp, directories.Tmps, session.Conversation);
        _all = [Workspace, Tmp];
    }

    public ConversationDirectory Workspace { get; }

    public ConversationDirectory Tmp { get; }

    // No kept directory sits under a shared name, so at most one of them rewrites a path.
    public string OnDisk(string path) => _all.Aggregate(path, (spelled, own) => own.OnDisk(spelled));

    public string BaseOnDisk(string basePath) => OnDisk(basePath.TrimStart('/'));

    public string PatternOnDisk(string pattern) => _all.Aggregate(pattern, (spelled, own) => own.PatternOnDisk(spelled));

    public bool Admits(string onDisk) => _all.All(own => own.Admits(onDisk));

    // Whether all that is at a place, what is beneath it too, is this conversation's to take or to write into.
    public bool AdmitsWhole(string place) => Admits(place) && !_all.Any(own => own.IsKeptBeneath(place));

    // Which of the conversation's own directories the path is in, if any.
    public ConversationDirectory? Holding(string onDisk) => _all.FirstOrDefault(own => own.Owns(onDisk));

    // Whether a walk's hit is something a walk from outside must not report: kept for some
    // conversation, or in the server's own directory at a shared name, which no caller's path means.
    public bool IsHidden(string fromRoot) => _all.Any(own => own.IsKept(fromRoot) || own.IsShadowed(fromRoot));

    public string Spelled(string text) => _all.Aggregate(text, (said, own) => own.Spelled(said));
}

// One directory a conversation has its own of, as the server's file tools reach it. A command finds
// it mounted at the name everybody uses; the server serves every conversation from one process and
// has no such mount, so it rewrites that name to the conversation's own directory on the way in,
// and back on the way out, and judges every path by where it physically lands.
public sealed class ConversationDirectory
{
    private readonly PathJail _root;
    private readonly PathJail _alias;
    private readonly PathJail _store;
    private readonly PathJail _own;
    private readonly Regex _ownOnDisk;
    private readonly string _aliasFromRoot;

    public ConversationDirectory(PathJail root, string alias, string store, ConversationKey key)
    {
        Key = key;
        _root = root;
        _alias = new PathJail(alias);
        _store = new PathJail(store);
        _own = new PathJail(Path.Combine(store, key.Segment));
        _aliasFromRoot = FromRoot(_alias.Root);
        // The directory as a whole name, never as the start of a longer key's.
        _ownOnDisk = new Regex(
            $"(?<rooted>{Regex.Escape(_own.Root)})(?![A-Za-z0-9_.-])|{Regex.Escape(FromRoot(_own.Root))}(?![A-Za-z0-9_.-])",
            RegexOptions.CultureInvariant);
    }

    public ConversationKey Key { get; }

    public string Directory => _own.Root;

    public string Trash => Path.Combine(_own.Root, ".trash");

    // The caller's path as the disk has it, relative to the mount root: the shared name becomes this
    // conversation's directory, and any other path is the caller's own spelling, untouched.
    public string OnDisk(string path)
    {
        var full = _root.Combine(path);
        return IsUnder(full, _alias.Root)
            ? FromRoot(Path.Join(_own.Root, full[_alias.Root.Length..]))
            : path;
    }

    // A glob's base is the mount's own, whatever slash it leads with, and its pattern is not a path:
    // only its literal start can name the workspace.
    public string BaseOnDisk(string basePath) => OnDisk(basePath.TrimStart('/'));

    public string PatternOnDisk(string pattern) =>
        Path.IsPathRooted(pattern) && IsUnder(pattern, _alias.Root)
            ? Path.Join(_own.Root, pattern[_alias.Root.Length..])
            : pattern;

    // Whether the path lands outside every conversation's directory of this kind, or inside this one. Asked of where it lands:
    // a command can leave a link to a sibling's directory anywhere it can write. And of where its own entry is, since a
    // sibling's link is the sibling's wherever it leads.
    public bool Admits(string onDisk)
    {
        var full = _root.Combine(onDisk);
        return (!_store.PhysicallyContains(full) || _own.PhysicallyContains(full))
               && (!_store.HoldsEntry(full) || _own.HoldsEntry(full));
    }

    // Whether a place, as the disk has it, holds everybody's directories of this kind.
    public bool IsKeptBeneath(string place) => PathJail.LandingOf(_store.Root) is { } store && IsUnder(store, place);

    public bool Owns(string onDisk) => _own.Contains(_root.Combine(onDisk));

    // Whether a walk's hit, relative to the mount root, sits among the kept directories.
    public bool IsKept(string fromRoot) => IsUnder(_root.Combine(fromRoot.TrimEnd('/')), _store.Root);

    // Whether a walk's hit is inside the directory the container itself has at the shared name:
    // every caller's path there means its own, so what is really there is nobody's to be shown.
    public bool IsShadowed(string fromRoot) =>
        _root.Combine(fromRoot.TrimEnd('/')) is var full && full != _alias.Root && IsUnder(full, _alias.Root);

    // Anything the tools said about this conversation's directory, said as the caller names it.
    public string Spelled(string text) =>
        _ownOnDisk.Replace(text, match => match.Groups["rooted"].Success ? _alias.Root : _aliasFromRoot);

    private string FromRoot(string full) => Path.GetRelativePath(_root.Root, full).Replace('\\', '/');

    private static bool IsUnder(string full, string directory) =>
        full.Equals(directory, StringComparison.Ordinal)
        || full.StartsWith(
            Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}