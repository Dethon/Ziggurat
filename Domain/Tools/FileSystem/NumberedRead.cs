using Domain.DTOs.FileSystem;

namespace Domain.Tools.FileSystem;

// Line-numbered read result matching the Sandbox/Vault file_read shape, for the files a mount renders
// from a record: the home's, and every watch.
public static class NumberedRead
{
    // The most one read returns of a file as long as whatever wrote it made it. Lines alone bound nothing: a generated
    // file is often a single one, however large it is.
    private const int MostLines = 500;
    private const int MostCharacters = 100_000;

    // Where a read of such a file starts, counted from none, and how many lines it keeps.
    public static (int From, int Most) PageOf(int? offset, int? limit) =>
        (Math.Max((offset ?? 1) - 1, 0), Math.Min(limit ?? MostLines, MostLines));

    public static FsResult<FsReadResult> Paged(string filePath, string text, int? offset, int? limit)
    {
        var lines = text.Split('\n');
        var (from, most) = PageOf(offset, limit);
        return Page(filePath, [.. lines.Skip(from).Take(most)], from, lines.Length);
    }

    // `kept`: the lines of the page (PageOf), of a file that has `totalLines`.
    public static FsResult<FsReadResult> Page(string filePath, IReadOnlyList<string> kept, int from, int totalLines)
    {
        var startIndex = Math.Min(from, totalLines);
        var window = kept.Select((line, i) => $"{startIndex + i + 1}: {line}").ToArray();
        var fitting = LinesWithin(window, MostCharacters);

        // A first line too long on its own is cut rather than left out, or no offset would get past it.
        var cutLine = fitting == 0 && window.Length > 0;
        var returned = cutLine ? 1 : fitting;
        var next = startIndex + returned;
        var more = next < totalLines;

        var suggestions = new[]
        {
            cutLine
                ? $"Line {next} is {kept[0].Length} characters long and was cut. Search the file for what you need of it."
                : null,
            more ? $"File has more content. Use offset={next + 1} to continue reading." : null
        }.OfType<string>().ToList();

        return new FsResult<FsReadResult>.Ok(new FsReadResult
        {
            FilePath = filePath,
            Content = cutLine ? window[0][..MostCharacters] : string.Join("\n", window.Take(fitting)),
            TotalLines = totalLines,
            Truncated = cutLine || more,
            Suggestion = suggestions.Count > 0 ? string.Join(" ", suggestions) : null
        });
    }

    private static int LinesWithin(IReadOnlyList<string> lines, int characters)
    {
        var total = 0L;
        return lines.TakeWhile(line => (total += line.Length + 1) <= characters).Count();
    }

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