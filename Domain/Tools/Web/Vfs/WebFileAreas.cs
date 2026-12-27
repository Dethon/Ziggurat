using System.Security.Cryptography;
using System.Text;
using Domain.Tools.Files;

namespace Domain.Tools.Web.Vfs;

// Where a file waits between the agent's mounts and the browser, a directory per conversation: the
// browser knows a conversation by its scope and the mount by its caller, and both name the same one.
// A staging place, not a store: bounded per conversation, and swept once nobody has touched it.
public sealed class WebFileAreas(string root, long maxAreaBytes)
{
    public const string MountPoint = "/web";

    public string Root { get; } = Path.GetFullPath(root);

    public long MaxAreaBytes => maxAreaBytes;

    // The scope is the conversation's, and holds whatever an agent or a channel named itself, so the
    // directory is named by its digest: nothing of it is spelled on disk.
    public WebFileArea For(string scope)
    {
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..32];
        var directory = Path.Combine(Root, name);
        Directory.CreateDirectory(directory);
        return new WebFileArea(directory, maxAreaBytes);
    }

    public int Sweep(TimeSpan keep, DateTimeOffset now)
    {
        if (!Directory.Exists(Root))
        {
            return 0;
        }

        var stale = Directory.EnumerateDirectories(Root)
            .Where(area => !ArrivingFiles.IsOne(Path.GetFileName(area.AsSpan())) && LastTouched(area) < now - keep)
            .ToList();
        stale.ForEach(area => Directory.Delete(area, recursive: true));
        return stale.Count;
    }

    private static DateTimeOffset LastTouched(string area) =>
        Directory.EnumerateFileSystemEntries(area, "*", SearchOption.AllDirectories)
            .Select(File.GetLastWriteTimeUtc)
            .Append(Directory.GetLastWriteTimeUtc(area))
            .Max();
}

public sealed class WebFileArea(string directory, long maxBytes)
{
    private const string FallbackName = "download";
    private const int MaxNameLength = 120;

    private readonly PathJail _jail = new(directory);

    public string Directory { get; } = directory;

    public long Room => maxBytes - Used;

    private long Used => new DirectoryInfo(Directory)
        .EnumerateFiles("*", SearchOption.AllDirectories)
        .Sum(file => file.Length);

    // The file a path names, spelled as the mount spells it or from the area's own root; null for
    // whatever is not a file here, another mount's path included.
    public string? Resolve(string spelled)
    {
        var inMount = spelled.StartsWith(WebFileAreas.MountPoint + "/", StringComparison.Ordinal)
            ? spelled[WebFileAreas.MountPoint.Length..]
            : spelled;
        var relative = inMount.TrimStart('/');

        return relative.Length > 0 && _jail.TryResolve(relative, out var resolved) && File.Exists(resolved)
            ? resolved
            : null;
    }

    // Where a file the page named may be kept. The name is the page's to suggest, so only a file's
    // name is taken from it, and one already here is kept beside, never written over.
    public string PathFor(string suggestedName)
    {
        var name = NameOf(suggestedName);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);

        return Enumerable.Range(1, int.MaxValue)
            .Select(n => Path.Combine(Directory, n == 1 ? name : $"{stem}-{n}{extension}"))
            .First(candidate => !Path.Exists(candidate));
    }

    public string Told(string onDisk) =>
        $"{WebFileAreas.MountPoint}/{Path.GetRelativePath(Directory, onDisk).Replace(Path.DirectorySeparatorChar, '/')}";

    private static string NameOf(string suggested)
    {
        var last = suggested.Split('/', '\\')[^1];
        var plain = new string([.. last.Select(c => char.IsLetterOrDigit(c) || " .-_()".Contains(c) ? c : '_')])
            .TrimStart('.', ' ')
            .TrimEnd(' ');

        return plain.Length switch
        {
            0 => FallbackName,
            > MaxNameLength => plain[..(MaxNameLength - Path.GetExtension(plain).Length)] + Path.GetExtension(plain),
            _ => plain
        };
    }
}