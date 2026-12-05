using System.Text.RegularExpressions;
using Domain.Channels;

namespace Domain.Tools.Files;

// The directories the sandbox keeps, as the container names them: the home every conversation
// shares, the one name every conversation finds its own workspace at, and the directory the
// workspaces are really kept in, one per conversation key.
public sealed record SandboxDirectories(string Home, string Workspace, string Workspaces);

// One conversation's workspace as the server's file tools reach it. A command finds it mounted at
// the name everybody uses; the server serves every conversation from one process and has no such
// mount, so it rewrites that name to the conversation's own directory on the way in, and back on
// the way out, and judges every path by where it physically lands.
public sealed class ConversationWorkspace
{
    private readonly PathJail _root;
    private readonly PathJail _alias;
    private readonly PathJail _store;
    private readonly PathJail _own;
    private readonly Regex _ownOnDisk;
    private readonly string _aliasFromRoot;

    public ConversationWorkspace(PathJail root, string alias, string store, ConversationKey key)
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

    // Whether the path lands outside every workspace, or inside this one. Asked of where it lands:
    // a command can leave a link to a sibling's directory anywhere it can write.
    public bool Admits(string onDisk)
    {
        var full = _root.Combine(onDisk);
        return !_store.PhysicallyContains(full) || _own.PhysicallyContains(full);
    }

    public bool Owns(string onDisk) => _own.Contains(_root.Combine(onDisk));

    // Whether a walk's hit, relative to the mount root, sits among the workspaces.
    public bool IsKept(string fromRoot) => IsUnder(_root.Combine(fromRoot.TrimEnd('/')), _store.Root);

    // Anything the tools said about this conversation's directory, said as the caller names it.
    public string Spelled(string text) =>
        _ownOnDisk.Replace(text, match => match.Groups["rooted"].Success ? _alias.Root : _aliasFromRoot);

    private string FromRoot(string full) => Path.GetRelativePath(_root.Root, full).Replace('\\', '/');

    private static bool IsUnder(string full, string directory) =>
        full.Equals(directory, StringComparison.Ordinal)
        || full.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}