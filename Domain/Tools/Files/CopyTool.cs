using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

public class CopyTool(string rootPath)
{
    private readonly PathJail _jail = new(rootPath);

    public FsResult<FsCopyResult> Run(string sourcePath, string destinationPath, bool overwrite, bool createDirectories) =>
        _jail.TryResolve(sourcePath, out var source) && _jail.TryResolve(destinationPath, out var destination)
            ? DiskTransfer.Copy(new DiskEnd(source, sourcePath), new DiskEnd(destination, destinationPath), overwrite, createDirectories)
            : FsError.Invalid<FsCopyResult>(PathJail.DeniedMessage);
}