using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

// One directory, and those above it that are not there.
public class MakeDirectoryTool(string rootPath)
{
    private readonly PathJail _jail = new(rootPath);

    public static string AlreadyExistsMessage(string path) => $"'{path}' is there already.";

    public FsResult<FsMakeDirectoryResult> Run(string path) => DiskFailure.Of($"'{path}' was not made.", () => Made(path));

    private FsResult<FsMakeDirectoryResult> Made(string path)
    {
        if (!_jail.TryLand(path.TrimEnd('/'), out var place))
        {
            return FsError.Invalid<FsMakeDirectoryResult>(PathJail.DeniedMessage);
        }

        if (Directory.Exists(place) || File.Exists(place))
        {
            return FsError.AlreadyExists<FsMakeDirectoryResult>(AlreadyExistsMessage(path));
        }

        if (DiskTransfer.NoWayTo(new DiskEnd(place, path), createDirectories: true) is { } blocked)
        {
            return new FsResult<FsMakeDirectoryResult>.Err(blocked);
        }

        Directory.CreateDirectory(place);
        return new FsResult<FsMakeDirectoryResult>.Ok(new FsMakeDirectoryResult { Status = "created", Path = path });
    }
}