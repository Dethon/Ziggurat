namespace Domain.Tools.Watches;

public enum WatchNodeKind
{
    Root, WatchDir, WatchFile, StatusFile, Unknown
}

public sealed record WatchNode(WatchNodeKind Kind, string? Id = null);

// A path under /watchers, relative to it, whoever keeps the watch: `<id>/watch.json`, with a read-only
// `status.json` beside it.
public static class WatchPath
{
    public const string WatchFileName = "watch.json";
    public const string StatusFileName = "status.json";

    public static WatchNode Parse(string relativePath)
    {
        var s = (relativePath ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return s.Length switch
        {
            0 => new WatchNode(WatchNodeKind.Root),
            1 => new WatchNode(WatchNodeKind.WatchDir, s[0]),
            2 when s[1] == WatchFileName => new WatchNode(WatchNodeKind.WatchFile, s[0]),
            2 when s[1] == StatusFileName => new WatchNode(WatchNodeKind.StatusFile, s[0]),
            _ => new WatchNode(WatchNodeKind.Unknown)
        };
    }

    // An id is a path segment, and for a home watch an automation's id too: a descriptive slug, nothing that
    // needs escaping in either place.
    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 80
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}