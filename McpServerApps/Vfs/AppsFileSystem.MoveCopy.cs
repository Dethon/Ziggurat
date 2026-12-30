using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

public sealed partial class AppsFileSystem
{
    public override async Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct)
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

                return await ChangeAsync(to.App, destinationPath, files => Task.FromResult(DiskTransfer.Move(
                    new DiskEnd(EntryIn(files, from).Full, sourcePath), new DiskEnd(EntryIn(files, to).Full, destinationPath),
                    overwrite, createDirectories)), ct);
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

        switch (await ResolveAsync(sourcePath, ct), await ResolveAsync(destinationPath, ct))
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

                if (Directory.Exists(from.Full) && DiskWalk.Entries(from.Full).Where(entry => !entry.IsDirectory)
                        .Select(file => Path.GetRelativePath(from.Full, file.Path).Replace('\\', '/'))
                        .Any(file => IsUnder(file, "node_modules") || IsUnder(file, ".git")))
                {
                    return NodeModules<FsCopyResult>();
                }

                return await ChangeAsync<FsCopyResult>(to.App, destinationPath, async files =>
                {
                    var source = from.App.Id == to.App.Id ? EntryIn(files, from).Full : from.Full;
                    var place = EntryIn(files, to).Full;
                    return await OverQuotaAsync(to.App, DiskTransfer.Growth(source, place), ct) is { } quota
                        ? new FsResult<FsCopyResult>.Err(quota)
                        : DiskTransfer.Copy(new DiskEnd(source, sourcePath), new DiskEnd(place, destinationPath), overwrite, createDirectories);
                }, ct);
            case (AppNode.Entry, AppNode.Missing { Slug: var slug }):
                return NoSuchApp<FsCopyResult>(slug);
            case (AppNode.Entry, _):
                return Invalid<FsCopyResult>($"'{destinationPath}' is not a path inside one of the person's apps.");
            default:
                return NotFound<FsCopyResult>(sourcePath);
        }
    }

    private async Task<FsResult<FsMoveResult>> RenameAsync(
        BuiltApp asked, string slug, string sourcePath, string destinationPath, CancellationToken ct)
    {
        if (!Slugs.IsValid(slug) || slug.Length > SlugLength)
        {
            return Invalid<FsMoveResult>(
                $"'{slug}' is no app slug: 1–{SlugLength} lowercase letters, digits and inner hyphens (it is part of the app's hostname).");
        }

        return await store.OneAtATimeAsync(asked, async app =>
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
        }, () => NotFound<FsMoveResult>(sourcePath), ct);
    }
}