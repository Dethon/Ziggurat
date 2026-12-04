using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

// Moving within one app (an app's directory moved is the app renamed) and copying between apps.
public sealed partial class AppsFileSystem
{
    public override async Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsMoveResult>();
        }

        var source = await ResolveAsync(sourcePath, ct);
        var destination = await ResolveAsync(destinationPath, ct);
        switch (source, destination)
        {
            case (AppNode.AppDirectory { App: var app }, AppNode.Missing { Relative: "", Slug: var slug }):
                return await RenameAsync(app, slug, sourcePath, destinationPath, ct);
            case (AppNode.AppDirectory, AppNode.AppDirectory):
                return FsError.AlreadyExists<FsMoveResult>($"'{destinationPath}' is already one of the person's apps.");
            case (AppNode.AppDirectory, _):
                return Invalid<FsMoveResult>("An app's directory moves only to /<new-slug>, which renames the app.");
            case (AppNode.Invalid invalid, _):
                return Invalid<FsMoveResult>(invalid.Reason);
            case (_, AppNode.Invalid invalid):
                return Invalid<FsMoveResult>(invalid.Reason);
            case (AppNode.Action { Name: var action }, _):
                return ExecutableOnly<FsMoveResult>(sourcePath, action);
            case (AppNode.Entry from, AppNode.Entry to) when File.Exists(from.Full) || Directory.Exists(from.Full):
                if (from.App.Id != to.App.Id)
                {
                    return Invalid<FsMoveResult>("A move stays within one app: copy between apps, then delete the source.");
                }

                if (from.Relative == AppManifest.FileName || to.Relative == AppManifest.FileName)
                {
                    return Invalid<FsMoveResult>($"{AppManifest.FileName} stays at the app's root: edit it in place.");
                }

                if ((WriteRefusal<FsMoveResult>(from) ?? WriteRefusal<FsMoveResult>(to)) is { } refused)
                {
                    return refused;
                }

                if (File.Exists(to.Full) || Directory.Exists(to.Full))
                {
                    return FsError.AlreadyExists<FsMoveResult>($"'{destinationPath}' already exists.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(to.Full)!);
                if (File.Exists(from.Full))
                {
                    File.Move(from.Full, to.Full);
                }
                else
                {
                    Directory.Move(from.Full, to.Full);
                }

                return new FsResult<FsMoveResult>.Ok(new FsMoveResult
                {
                    Status = "success", Message = "moved", Source = sourcePath, Destination = destinationPath
                });
            case (AppNode.Entry, AppNode.Missing { Slug: var slug }):
                return NoSuchApp<FsMoveResult>(slug);
            case (AppNode.Entry, _):
                return Invalid<FsMoveResult>($"'{destinationPath}' is not a path inside one of the person's apps.");
            default:
                return NotFound<FsMoveResult>(sourcePath);
        }
    }

    public override async Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
        bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsCopyResult>();
        }

        var source = await ResolveAsync(sourcePath, ct);
        var destination = await ResolveAsync(destinationPath, ct);
        switch (source, destination)
        {
            case (AppNode.Invalid invalid, _):
                return Invalid<FsCopyResult>(invalid.Reason);
            case (_, AppNode.Invalid invalid):
                return Invalid<FsCopyResult>(invalid.Reason);
            case (AppNode.Action { Name: var action }, _):
                return ExecutableOnly<FsCopyResult>(sourcePath, action);
            case (AppNode.AppDirectory, _):
                return Invalid<FsCopyResult>("A whole app is not copied: copy the files it holds into another app.");
            case (AppNode.Entry from, AppNode.Entry to) when File.Exists(from.Full) || Directory.Exists(from.Full):
                if (to.Relative == AppManifest.FileName)
                {
                    return Invalid<FsCopyResult>($"{AppManifest.FileName} is written as text, so it is checked before it is kept.");
                }

                if (WriteRefusal<FsCopyResult>(to) is { } refused)
                {
                    return refused;
                }

                var files = File.Exists(from.Full)
                    ? [(Source: from.Full, Relative: "")]
                    : Directory.EnumerateFiles(from.Full, "*", SearchOption.AllDirectories)
                        .Select(file => (Source: file, Relative: Path.GetRelativePath(from.Full, file).Replace('\\', '/')))
                        .ToList();
                if (files.Any(f => IsUnder(f.Relative, "node_modules") || IsUnder(f.Relative, ".git")))
                {
                    return NodeModules<FsCopyResult>();
                }

                if ((File.Exists(to.Full) || Directory.Exists(to.Full)) && !overwrite)
                {
                    return FsError.AlreadyExists<FsCopyResult>($"'{destinationPath}' already exists: set overwrite to replace it.");
                }

                if (!createDirectories && !Directory.Exists(Path.GetDirectoryName(to.Full)))
                {
                    return NotFound<FsCopyResult>(Path.GetDirectoryName(destinationPath)!.Replace('\\', '/'));
                }

                var bytes = files.Sum(f => new FileInfo(f.Source).Length);
                if (OverQuota<FsCopyResult>(to.App, bytes, 0) is { } quota)
                {
                    return quota;
                }

                foreach (var (file, relative) in files)
                {
                    var target = relative.Length == 0 ? to.Full : Path.Combine(to.Full, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: true);
                }

                return new FsResult<FsCopyResult>.Ok(new FsCopyResult
                {
                    Status = "copied", Source = sourcePath, Destination = destinationPath, Bytes = bytes
                });
            case (AppNode.Entry, AppNode.Missing { Slug: var slug }):
                return NoSuchApp<FsCopyResult>(slug);
            case (AppNode.Entry, _):
                return Invalid<FsCopyResult>($"'{destinationPath}' is not a path inside one of the person's apps.");
            default:
                return NotFound<FsCopyResult>(sourcePath);
        }
    }

    private async Task<FsResult<FsMoveResult>> RenameAsync(
        BuiltApp app, string slug, string sourcePath, string destinationPath, CancellationToken ct)
    {
        if (!Slugs.IsValid(slug) || slug.Length > SlugLength)
        {
            return Invalid<FsMoveResult>(
                $"'{slug}' is no app slug: 1–{SlugLength} lowercase letters, digits and inner hyphens (it is part of the app's hostname).");
        }

        return await store.OneAtATimeAsync(app.HouseholdId, async () =>
        {
            if ((await store.ListAsync(app.HouseholdId, app.Author, ct)).Any(other => other.Slug == slug))
            {
                return FsError.AlreadyExists<FsMoveResult>($"'/{slug}' is already one of the person's apps.");
            }

            await store.SaveAsync(app with { Slug = slug }, ct);
            return new FsResult<FsMoveResult>.Ok(new FsMoveResult
            {
                Status = "success",
                Message = $"renamed the app; it is served at {BuiltAppId.Link(slug, app.Id, appsDomain)} and its old link still opens it",
                Source = sourcePath,
                Destination = destinationPath
            });
        }, ct);
    }
}