using Domain.DTOs.FileSystem;
using Domain.Tools.Files;

namespace Domain.Tools.Text;

public class TextCreateTool(string vaultPath, string[]? allowedExtensions, ArrivingFiles arriving)
{
    private readonly PathJail _jail = new(vaultPath);
    private readonly BlobWriteTool _write = new(vaultPath, arriving);

    protected const string Description = """
                                         Creates a new text or markdown file in the vault.

                                         Use this to create new notes, documentation, or configuration files.
                                         The file must not already exist.

                                         Parameters:
                                         - filePath: Path for the new file (relative to vault or absolute)
                                         - content: Initial content for the file
                                         - createDirectories: Create parent directories if they don't exist (default: true)

                                         Examples:
                                         - Create a note: filePath="notes/new-topic.md", content="# New Topic\n\nContent here..."
                                         - Create config: filePath="config/settings.json", content="{\"key\": \"value\"}"
                                         """;

    public async Task<FsResult<FsCreateResult>> RunAsync(
        string filePath, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (!_jail.TryResolve(filePath, out var fullPath))
        {
            return FsError.Invalid<FsCreateResult>(PathJail.DeniedMessage);
        }

        if (!TextFile.Admits(allowedExtensions, fullPath))
        {
            return FsError.Invalid<FsCreateResult>(
                $"File extension '{Path.GetExtension(fullPath).ToLowerInvariant()}' not allowed. Allowed: {string.Join(", ", allowedExtensions!)}");
        }

        if (!overwrite && File.Exists(fullPath))
        {
            return FsError.AlreadyExists<FsCreateResult>(AlreadyExistsMessage(filePath));
        }

        var written = await _write.RunAsync(
            BlobPart.Whole(filePath, TextFile.Unmarked.GetBytes(content), overwrite, createDirectories), ct);
        if (!written.TryGetValue(out var made, out var unwritten))
        {
            return new FsResult<FsCreateResult>.Err(unwritten);
        }

        return new FsResult<FsCreateResult>.Ok(new FsCreateResult
        {
            Status = "created",
            FilePath = Path.GetRelativePath(vaultPath, fullPath).Replace('\\', '/'),
            Size = FormatFileSize(made.TotalBytes),
            Lines = content.Split('\n').Length
        });
    }

    // A create that would overwrite without saying so, named once for every judge of one (a mocked create too).
    public static string AlreadyExistsMessage(string filePath) =>
        $"File already exists: {filePath}. Use the edit tool to modify existing files.";

    internal static string FormatFileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes}B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1}KB",
        _ => $"{bytes / (1024.0 * 1024.0):F1}MB"
    };
}