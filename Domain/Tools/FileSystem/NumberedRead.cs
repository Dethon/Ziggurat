using Domain.DTOs.FileSystem;

namespace Domain.Tools.FileSystem;

// Line-numbered read result matching the Sandbox/Vault file_read shape, for the files a mount renders
// from a record: the home's, and every watch.
public static class NumberedRead
{
    public static FsResult<FsReadResult> Of(string filePath, string text, int? offset, int? limit)
    {
        var allLines = text.Split('\n');
        var start = Math.Clamp((offset ?? 1) - 1, 0, allLines.Length);
        var remaining = allLines.Skip(start).ToArray();
        var take = Math.Min(limit ?? remaining.Length, remaining.Length);
        var content = string.Join("\n", remaining.Take(take).Select((l, i) => $"{start + i + 1}: {l}"));
        var truncated = take < remaining.Length;

        return new FsResult<FsReadResult>.Ok(new FsReadResult
        {
            FilePath = filePath,
            Content = content,
            TotalLines = allLines.Length,
            Truncated = truncated,
            Suggestion = truncated ? $"Use offset={start + take + 1} to continue reading." : null
        });
    }

    // The text a numbered read was rendered from: each line's "<n>: " taken off where every line carries
    // its own number in order from the first; any other text is answered as it is.
    public static string TextOf(string content)
    {
        var lines = content.Split('\n');
        var prefixes = lines.Select((_, i) => $"{i + 1}: ").ToList();
        return lines.Zip(prefixes).All(l => l.First.StartsWith(l.Second, StringComparison.Ordinal))
            ? string.Join("\n", lines.Zip(prefixes).Select(l => l.First[l.Second.Length..]))
            : content;
    }
}