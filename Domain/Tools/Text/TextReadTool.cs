using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;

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
        var (from, most) = NumberedRead.PageOf(offset, limit);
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

        return NumberedRead.Page(fullPath, kept, from, totalLines);
    }
}