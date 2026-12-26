using System.Text.RegularExpressions;

namespace Infrastructure.Clients.Browser;

// One line of a snapshot, read back: `- role "name" [ref=e-N]: value [state]`. The name and the value are the
// page's to write, so a ref is read only from the place a capture puts it.
internal static partial class SnapshotLine
{
    public static string? RefOf(string? line) =>
        RefPattern().Match(line ?? "") is { Success: true } match ? match.Groups["ref"].Value : null;

    public static string WithoutRef(string line) => RefPattern().Replace(line, "${element}");

    // A quote inside a name is escaped and a backslash is not, so one that ends a name is tried as itself last.
    [GeneratedRegex("""^(?<element>\s*- [^\s"]+(?: "(?:\\"|[^"])*")?) \[ref=(?<ref>e-\d+)\]""")]
    private static partial Regex RefPattern();
}