using Domain.DTOs.FileSystem;
using Domain.Tools.Files;

namespace Domain.Tools.Text;

public class TextReadTool(string vaultPath, string[]? allowedExtensions)
    : TextToolBase(vaultPath, allowedExtensions)
{
    protected const string Description = """
                                         Reads a text file and returns its content with line numbers.

                                         Returns content formatted as "1: first line\n2: second line\n..." with trailing metadata.
                                         Large files are truncated at 500 lines or 100,000 characters — use offset and limit for pagination.

                                         Parameters:
                                         - filePath: Path to file (absolute or relative to vault)
                                         - offset: Start from this line number (1-based, default: 1)
                                         - limit: Max lines to return (default: all remaining lines)
                                         """;

    private const int MaxReturnLines = 500;

    // Lines alone bound nothing: a generated file is often a single one, however large it is.
    private const int MaxReturnCharacters = 100_000;

    public FsResult<FsReadResult> Run(string filePath, int? offset = null, int? limit = null) =>
        DiskFailure.Reading(filePath, () => Read(filePath, offset, limit));

    private FsResult<FsReadResult> Read(string filePath, int? offset, int? limit)
    {
        if (!ResolveExistingFile(filePath).TryGetValue(out var fullPath, out var error))
        {
            return new FsResult<FsReadResult>.Err(error);
        }

        using var reader = TextFile.Open(fullPath);
        if (reader is null)
        {
            return FsError.Invalid<FsReadResult>(TextFile.NotText(filePath));
        }

        // One pass that keeps only the lines it returns: a file here is as large as a log, and counting
        // its lines is no reason to hold them.
        var from = Math.Max((offset ?? 1) - 1, 0);
        var most = Math.Min(limit ?? MaxReturnLines, MaxReturnLines);
        var kept = new List<string>();
        var totalLines = 0;
        while (reader.ReadLine() is { } line)
        {
            if (totalLines >= from && kept.Count < most)
            {
                kept.Add(line);
            }

            totalLines++;
        }

        var startIndex = Math.Min(from, totalLines);
        var window = kept.Select((line, i) => $"{startIndex + i + 1}: {line}").ToArray();
        var fitting = LinesWithin(window, MaxReturnCharacters);

        // A first line too long on its own is cut rather than left out, or no offset would get past it.
        var cutLine = fitting == 0 && window.Length > 0;
        var returned = cutLine ? 1 : fitting;
        var content = cutLine ? window[0][..MaxReturnCharacters] : string.Join("\n", window.Take(fitting));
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
            FilePath = fullPath,
            Content = content,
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
}