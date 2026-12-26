using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Domain.Tools.Text;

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

                if (File.Exists(entry.Full) && !overwrite)
                {
                    return FsError.AlreadyExists<FsCreateResult>($"'{path}' already exists: set overwrite to replace it.");
                }

                if (Directory.Exists(entry.Full))
                {
                    return Invalid<FsCreateResult>($"'{path}' is a directory.");
                }

                if (entry.Relative == AppManifest.FileName && await ManifestRefusalAsync<FsCreateResult>(content, ct) is { } manifest)
                {
                    return manifest;
                }

                var parent = Path.GetDirectoryName(entry.Full)!;
                if (!Directory.Exists(parent) && !createDirectories)
                {
                    return NotFound<FsCreateResult>(Path.GetDirectoryName(path)!.Replace('\\', '/'));
                }

                var bytes = System.Text.Encoding.UTF8.GetByteCount(content);
                if (await OverQuotaAsync<FsCreateResult>(entry.App, bytes, ExistingLength(entry.Full), ct) is { } quota)
                {
                    return quota;
                }

                Directory.CreateDirectory(parent);
                var existed = File.Exists(entry.Full);
                await File.WriteAllTextAsync(entry.Full, content, ct);
                return new FsResult<FsCreateResult>.Ok(new FsCreateResult
                {
                    Status = existed ? "overwritten" : "created",
                    FilePath = path,
                    Size = bytes.ToString(),
                    Lines = content.Split('\n').Length
                });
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

                if (!TextFile.Whole(entry.Full, path).TryGetValue(out var text, out var notText))
                {
                    return new FsResult<FsEditResult>.Err(notText);
                }

                if (!TextEditTool.Apply(text, edits).TryGetValue(out var applied, out var error))
                {
                    return new FsResult<FsEditResult>.Err(error);
                }

                if (entry.Relative == AppManifest.FileName && await ManifestRefusalAsync<FsEditResult>(applied.Content, ct) is { } manifest)
                {
                    return manifest;
                }

                if (await OverQuotaAsync<FsEditResult>(entry.App, System.Text.Encoding.UTF8.GetByteCount(applied.Content), ExistingLength(entry.Full), ct)
                    is { } quota)
                {
                    return quota;
                }

                await File.WriteAllTextAsync(entry.Full, applied.Content, ct);
                return new FsResult<FsEditResult>.Ok(new FsEditResult
                {
                    Status = "success",
                    FilePath = path,
                    TotalOccurrencesReplaced = applied.TotalReplaced,
                    Edits = applied.Edits
                });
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

                await store.OneAtATimeAsync(app.HouseholdId, async () =>
                {
                    await store.DeleteAsync(app);
                    return true;
                }, ct);
                return Removed(path, $"deleted the app {app.Slug}: its repository and its link are gone");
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

                if (File.Exists(entry.Full))
                {
                    File.Delete(entry.Full);
                }
                else
                {
                    Directory.Delete(entry.Full, recursive: true);
                }

                return Removed(path, "deleted");
            default:
                return NotFound<FsRemoveResult>(path);
        }
    }

    // A copy from another mount, or a sandbox command writing anything not text, streams here a chunk at a time.
    public override async Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
        string path, string contentBase64, long offset, bool overwrite, bool createDirectories, CancellationToken ct)
    {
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

                var added = (long)(contentBase64.Length / 4 * 3);
                var replaced = offset == 0 ? ExistingLength(entry.Full) : 0;
                if (await OverQuotaAsync<FsBlobWriteResult>(entry.App, added, replaced, ct) is { } quota)
                {
                    return quota;
                }

                var written = new BlobWriteTool(store.Repository(entry.App).WorkTree)
                    .Run(entry.Full, contentBase64, offset, overwrite, createDirectories);
                return AsAsked(written, entry.Full, path).Map(w => w with { Path = path });
            default:
                return Invalid<FsBlobWriteResult>($"Write a file inside an app: /<slug>/<file> (got '{path}').");
        }
    }

    public override async Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct)
    {
        long offset = 0;
        var first = true;
        await foreach (var chunk in chunks.WithCancellation(ct))
        {
            await writeAsync(chunk.ToArray(), offset);
            offset += chunk.Length;
            first = false;
        }

        if (first)
        {
            await writeAsync([], 0);
        }

        return offset;

        async Task writeAsync(byte[] bytes, long at)
        {
            if (!(await WriteBlobAsync(path, Convert.ToBase64String(bytes), at, overwrite, createDirectories, ct))
                .TryGetValue(out _, out var error))
            {
                throw new FileSystemOperationException(error);
            }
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
                return Quota<FsCreateResult>("apps per household", store.Quotas.AppsPerHousehold,
                    "Delete an app the household no longer uses before creating another.");
            }

            if (System.Text.Encoding.UTF8.GetByteCount(manifest) > store.Quotas.BytesPerRepository)
            {
                return Quota<FsCreateResult>("bytes per repository", store.Quotas.BytesPerRepository, "Keep the manifest small.");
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

    private static long ExistingLength(string full) => File.Exists(full) ? new FileInfo(full).Length : 0;

    private static FsResult<FsRemoveResult> Removed(string path, string message) =>
        new FsResult<FsRemoveResult>.Ok(new FsRemoveResult { Status = "deleted", Message = message, OriginalPath = path, TrashPath = "" });
}