namespace Domain.Contracts;

public interface IFileSystemClient
{
    GlobWalk Glob(string basePath, string pattern, CancellationToken cancellationToken = default);
    Task Move(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);
    Task RemoveDirectory(string path, CancellationToken cancellationToken = default);
    Task<string> MoveToTrash(string path, CancellationToken cancellationToken = default);

    // Into a trash the caller names, for a root that keeps more than one.
    Task<string> MoveToTrashIn(string path, string trashDirectory, CancellationToken cancellationToken = default);
}