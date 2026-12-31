using Domain.Tools.FileSystem;

namespace Domain.Tools.Mail.Vfs;

// Whether a glob could match anything directly inside a directory, so that a listing of a mailbox's folders does not read
// every message in them.
internal static class GlobReach
{
    public static Func<string, bool> Of(string? basePath, string pattern)
    {
        var globs = GlobBraceExpander.Expand($"{basePath?.Trim('/')}/{pattern}")
            .Select(glob => glob.Split('/', StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        return directory =>
        {
            var segments = directory.Split('/');
            return globs.Any(glob => Reaches(glob, segments));
        };
    }

    private static bool Reaches(string[] glob, string[] segments)
    {
        var plain = glob.TakeWhile(segment => !segment.Contains("**", StringComparison.Ordinal)).ToList();
        var recursive = plain.Count < glob.Length;
        // A message in the directory, or a file of one.
        return (recursive ? plain.Count <= segments.Length + 2 : plain.Count - segments.Length is 1 or 2)
               && plain.Zip(segments).All(pair => GlobRegex.CompileMatcher(pair.First)(pair.Second));
    }
}