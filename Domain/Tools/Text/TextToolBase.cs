using Domain.DTOs.FileSystem;
using Domain.Tools.Files;

namespace Domain.Tools.Text;

public abstract class TextToolBase(string vaultPath, string[]? allowedExtensions)
{
    protected PathJail Jail { get; } = new(vaultPath);

    protected string VaultPath => vaultPath;
    protected bool Admits(string path) => TextFile.Admits(allowedExtensions, path);

    // Resolves a caller path to an existing file whose name the mount takes, or says which of those
    // three things went wrong. Every text tool starts here, so they all reject the same way. Whether
    // the file holds text is told as each opens it (TextFile), in the one open it makes.
    protected FsResult<string> ResolveExistingFile(string filePath)
    {
        if (!Jail.TryResolve(filePath, out var fullPath))
        {
            return FsError.Invalid<string>(PathJail.DeniedMessage);
        }

        if (!File.Exists(fullPath))
        {
            return FsError.NotFound<string>(filePath);
        }

        return Admits(fullPath)
            ? new FsResult<string>.Ok(fullPath)
            : FsError.Invalid<string>(
                $"File type '{Path.GetExtension(fullPath).ToLowerInvariant()}' not allowed. Allowed: {string.Join(", ", allowedExtensions!)}");
    }
}