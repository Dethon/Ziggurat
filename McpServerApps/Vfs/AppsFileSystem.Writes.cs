using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;
using Domain.Tools.Text;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

public sealed partial class AppsFileSystem
{
    public override async Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (_author is not { } author)
        {
            return Nobody<FsCreateResult>();
        }

        switch (await ResolveAsync(path, ct))
        {
            case AppNode.Missing { Slug: var slug, Relative: AppManifest.FileName }:
                return await CreateAppAsync(author, slug, path, content, ct);
            case AppNode.Missing { Slug: var slug }:
                return NoSuchApp<FsCreateResult>(slug);
            case AppNode.Root or AppNode.AppDirectory:
                return Invalid<FsCreateResult>($"Write a file, not a directory: an app is created by writing /<slug>/{AppManifest.FileName}.");
            case AppNode.Action { Name: var action }:
                return ExecutableOnly<FsCreateResult>(path, action);
            case AppNode.Invalid { Reason: var reason }:
                return Invalid<FsCreateResult>(reason);
            case AppNode.Entry entry:
                if (WriteRefusal<FsCreateResult>(entry) is { } refused)
                {
                    return refused;
                }

                if (entry.Relative == AppManifest.FileName && await ManifestRefusalAsync<FsCreateResult>(content, ct) is { } manifest)
                {
                    return manifest;
                }

                return await ChangeAsync(entry, path, async own =>
                {
                    var existed = File.Exists(own.Full);
                    if (existed && !overwrite)
                    {
                        return FsError.AlreadyExists<FsCreateResult>($"'{path}' already exists: set overwrite to replace it.");
                    }

                    var part = BlobPart.Whole(path, TextFile.Unmarked.GetBytes(content), overwrite, createDirectories);
                    return (await PutAsync(own, part, ct)).TryGetValue(out var made, out var unwritten)
                        ? new FsResult<FsCreateResult>.Ok(new FsCreateResult
                        {
                            Status = existed ? "overwritten" : "created",
                            FilePath = path,
                            Size = made.TotalBytes.ToString(),
                            Lines = content.Split('\n').Length
                        })
                        : new FsResult<FsCreateResult>.Err(unwritten);
                }, ct);
            default:
                return NotFound<FsCreateResult>(path);
        }
    }

    public override async Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsEditResult>();
        }

        switch (await ResolveAsync(path, ct))
        {
            case AppNode.Action { Name: var action }:
                return ExecutableOnly<FsEditResult>(path, action);
            case AppNode.Invalid { Reason: var reason }:
                return Invalid<FsEditResult>(reason);
            case AppNode.Entry entry when File.Exists(entry.Full):
                if (WriteRefusal<FsEditResult>(entry) is { } refused)
                {
                    return refused;
                }

                if (edits.Count == 0)
                {
                    return Invalid<FsEditResult>("edits must contain at least one entry.");
                }

                return await ChangeAsync(entry, path, async own =>
                {
                    if (!TextFile.Whole(own.Full, path).TryGetValue(out var whole, out var notText))
                    {
                        return new FsResult<FsEditResult>.Err(notText);
                    }

                    if (!TextEditTool.Apply(whole.Text, edits).TryGetValue(out var applied, out var error))
                    {
                        return new FsResult<FsEditResult>.Err(error);
                    }

                    if (own.Relative == AppManifest.FileName && await ManifestRefusalAsync<FsEditResult>(applied.Content, ct) is { } manifest)
                    {
                        return manifest;
                    }

                    var part = BlobPart.Whole(path, whole.With(applied.Content), overwrite: true, createDirectories: false);
                    return (await PutAsync(own, part, ct)).TryGetValue(out _, out var unwritten)
                        ? new FsResult<FsEditResult>.Ok(new FsEditResult
                        {
                            Status = "success",
                            FilePath = path,
                            TotalOccurrencesReplaced = applied.TotalReplaced,
                            Edits = applied.Edits
                        })
                        : new FsResult<FsEditResult>.Err(unwritten);
                }, ct);
            default:
                return NotFound<FsEditResult>(path);
        }
    }

    public override async Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsRemoveResult>();
        }

        switch (await ResolveAsync(path, ct))
        {
            case AppNode.AppDirectory { App: var app }:
                if (await SharedRefusalAsync<FsRemoveResult>(app, ct) is { } shared)
                {
                    return shared;
                }

                return await store.OneAtATimeAsync(app, async now =>
                {
                    await store.DeleteAsync(now);
                    return Removed(path, $"deleted the app {now.Slug}: its repository and its link are gone");
                }, () => NotFound<FsRemoveResult>(path), ct);
            case AppNode.Action { Name: var action }:
                return ExecutableOnly<FsRemoveResult>(path, action);
            case AppNode.Root:
                return Invalid<FsRemoveResult>("Remove one app's directory, /<slug>, never the whole mount.");
            case AppNode.Invalid { Reason: var reason }:
                return Invalid<FsRemoveResult>(reason);
            case AppNode.Entry { Relative: AppManifest.FileName } entry when File.Exists(entry.Full):
                return Invalid<FsRemoveResult>(
                    $"{AppManifest.FileName} is what makes /{entry.App.Slug} an app: remove the app's directory to delete the app.");
            case AppNode.Entry entry when File.Exists(entry.Full) || Directory.Exists(entry.Full):
                if (WriteRefusal<FsRemoveResult>(entry) is { } refused)
                {
                    return refused;
                }

                return await ChangeAsync(entry, path, own =>
                {
                    if (File.Exists(own.Full))
                    {
                        File.Delete(own.Full);
                    }
                    else if (Directory.Exists(own.Full))
                    {
                        Directory.Delete(own.Full, recursive: true);
                    }
                    else
                    {
                        return Task.FromResult(NotFound<FsRemoveResult>(path));
                    }

                    return Task.FromResult(Removed(path, "deleted"));
                }, ct);
            default:
                return NotFound<FsRemoveResult>(path);
        }
    }

    // A copy from another mount, or a sandbox command writing anything not text, streams here a chunk at a time.
    public override async Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(BlobPart part, CancellationToken ct)
    {
        var path = part.Path;
        if (_author is null)
        {
            return Nobody<FsBlobWriteResult>();
        }

        switch (await ResolveAsync(path, ct))
        {
            case AppNode.Missing { Slug: var slug }:
                return NoSuchApp<FsBlobWriteResult>(slug);
            case AppNode.Action { Name: var action }:
                return ExecutableOnly<FsBlobWriteResult>(path, action);
            case AppNode.Invalid { Reason: var reason }:
                return Invalid<FsBlobWriteResult>(reason);
            case AppNode.Entry { Relative: AppManifest.FileName }:
                return Invalid<FsBlobWriteResult>($"{AppManifest.FileName} is written as text, so it is checked before it is kept.");
            case AppNode.Entry entry:
                if (WriteRefusal<FsBlobWriteResult>(entry) is { } refused)
                {
                    return refused;
                }

                return await ChangeAsync(entry, path, own => PutAsync(own, part, ct), ct);
            default:
                return Invalid<FsBlobWriteResult>($"Write a file inside an app: /<slug>/<file> (got '{path}').");
        }
    }

    private async Task<FsResult<FsCreateResult>> CreateAppAsync(
        Account author, string slug, string path, string manifest, CancellationToken ct)
    {
        if (!Slugs.IsValid(slug) || slug.Length > SlugLength)
        {
            return Invalid<FsCreateResult>(
                $"'{slug}' is no app slug: 1–{SlugLength} lowercase letters, digits and inner hyphens (it is part of the app's hostname).");
        }

        if (await ManifestRefusalAsync<FsCreateResult>(manifest, ct) is { } refused)
        {
            return refused;
        }

        return await store.OneAtATimeAsync(author.TenantId, async () =>
        {
            var household = await store.ListAsync(author.TenantId, ct);
            if (household.Any(app => app.Author == author && app.Slug == slug))
            {
                return FsError.AlreadyExists<FsCreateResult>($"'/{slug}' is already one of the person's apps.");
            }

            if (household.Count >= store.Quotas.AppsPerHousehold)
            {
                return new FsResult<FsCreateResult>.Err(Quota("apps per household", store.Quotas.AppsPerHousehold,
                    "Delete an app the household no longer uses before creating another."));
            }

            if (System.Text.Encoding.UTF8.GetByteCount(manifest) > store.Quotas.BytesPerRepository)
            {
                return new FsResult<FsCreateResult>.Err(
                    Quota("bytes per repository", store.Quotas.BytesPerRepository, "Keep the manifest small."));
            }

            var app = await store.CreateAsync(author.TenantId, author, _agentId!, slug, manifest, ct);
            return new FsResult<FsCreateResult>.Ok(new FsCreateResult
            {
                Status = "created",
                FilePath = path,
                Size = System.Text.Encoding.UTF8.GetByteCount(manifest).ToString(),
                Lines = manifest.Split('\n').Length,
                Note = $"Created the app {slug} (id {app.Id}). Write its files under /apps/{slug}/, then run ./{AppActions.Publish} there "
                       + $"to serve it at {BuiltAppId.Link(slug, app.Id, appsDomain)}."
            });
        }, ct);
    }

    private Task<FsResult<T>> ChangeAsync<T>(AppNode.Entry entry, string path, Func<AppNode.Entry, Task<FsResult<T>>> change, CancellationToken ct)
        where T : class =>
        ChangeAsync(entry.App, path, files => change(EntryIn(files, entry)), ct);

    // A change made in the calling conversation's own files, where a path met before is found again (EntryIn). One that
    // failed part of the way changed something.
    private Task<FsResult<T>> ChangeAsync<T>(BuiltApp app, string path, Func<WorkingFiles, Task<FsResult<T>>> change, CancellationToken ct)
        where T : class =>
        copies.ChangeAsync(app, _workspace!, async files =>
        {
            var answer = await change(files);
            return (answer, answer is FsResult<T>.Ok or FsResult<T>.Err { Error.ErrorCode: ToolError.Codes.PartialSuccess });
        }, () => NotFound<T>(path), ct);

    // Bytes and text alike: in the app's place for it, within its quota.
    private Task<FsResult<FsBlobWriteResult>> PutAsync(AppNode.Entry entry, BlobPart part, CancellationToken ct) =>
        new BlobWriteTool(entry.Base, arriving).RunAsync(
            part, ct, entry.Full, growth => OverQuotaAsync(entry.App, growth, ct));

    private static FsResult<FsRemoveResult> Removed(string path, string message) =>
        new FsResult<FsRemoveResult>.Ok(new FsRemoveResult { Status = "deleted", Message = message, OriginalPath = path, TrashPath = "" });
}