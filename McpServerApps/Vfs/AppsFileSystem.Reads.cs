using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;
using Domain.Tools.Text;

namespace McpServerApps.Vfs;

// Listing, reading and searching the apps.
public sealed partial class AppsFileSystem
{
    public override async Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct)
    {
        if (!GlobPrologue(basePath, pattern).TryGetValue(out var scope, out var invalidPattern))
        {
            return new FsResult<FsGlobResult>.Err(invalidPattern);
        }

        if (_author is not { } author)
        {
            return Nobody<FsGlobResult>();
        }

        var apps = await store.ListAsync(author.TenantId, author, ct);
        var candidates = apps.SelectMany(app => Listing(app).Select(c => (c.Path, c.IsDirectory))).ToList();
        var actions = apps.SelectMany(app => AppActions.Actions.Select(action => $"/{app.Slug}/{action}")).ToHashSet(StringComparer.Ordinal);
        return Glob(
            pattern,
            () =>
            [
                .. candidates
                    .Where(c => (!scope.DirsOnly || c.IsDirectory) && scope.Matches(c.Path))
                    .Select(c => c.IsDirectory ? $"/{c.Path}/" : $"/{c.Path}")
                    .OrderBy(p => p, StringComparer.Ordinal)
            ],
            actions.Contains);
    }

    public override async Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsInfoResult>();
        }

        return await ResolveAsync(path, ct) switch
        {
            AppNode.Root or AppNode.AppDirectory => Info(path, true, true),
            AppNode.Action => new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = path, IsDirectory = false, Executable = true }),
            AppNode.Entry { Full: var full } when File.Exists(full) => new FsResult<FsInfoResult>.Ok(new FsInfoResult
            {
                Exists = true,
                Path = path,
                IsDirectory = false,
                Size = new FileInfo(full).Length,
                LastModified = File.GetLastWriteTimeUtc(full).ToString("O")
            }),
            AppNode.Entry { Full: var full } when Directory.Exists(full) => new FsResult<FsInfoResult>.Ok(new FsInfoResult
            {
                Exists = true, Path = path, IsDirectory = true, LastModified = Directory.GetLastWriteTimeUtc(full).ToString("O")
            }),
            AppNode.Invalid { Reason: var reason } => Invalid<FsInfoResult>(reason),
            _ => Info(path, false, null)
        };
    }

    public override async Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsReadResult>();
        }

        return await ResolveAsync(path, ct) switch
        {
            AppNode.Action { Name: var action } => ExecutableOnly<FsReadResult>(path, action),
            AppNode.Entry { Full: var full, Base: var root } when File.Exists(full) =>
                new TextReadTool(root, _textFiles).Run(full, offset, limit)
                    .Map(read => read with { FilePath = path }),
            AppNode.Root or AppNode.AppDirectory => Invalid<FsReadResult>($"'{path}' is a directory: glob it to list it."),
            AppNode.Entry { Full: var full } when Directory.Exists(full) => Invalid<FsReadResult>($"'{path}' is a directory: glob it to list it."),
            AppNode.Invalid { Reason: var reason } => Invalid<FsReadResult>(reason),
            _ => NotFound<FsReadResult>(path)
        };
    }

    public override async Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
        string? directoryPath, string? filePattern, int maxResults, int contextLines,
        VfsTextSearchOutputMode outputMode, CancellationToken ct)
    {
        if (_author is not { } author)
        {
            return Nobody<FsSearchResult>();
        }

        if (!CompileFilePattern(filePattern).TryGetValue(out var admits, out var patternError))
        {
            return new FsResult<FsSearchResult>.Err(patternError);
        }

        var scope = (path ?? directoryPath ?? "").Trim('/');
        var files = (await store.ListAsync(author.TenantId, author, ct))
            .SelectMany(app => Listing(app).Where(c => !c.IsDirectory).Select(c => (App: app, c.Path, c.Full)))
            .Where(f => scope.Length == 0 || f.Path == scope || f.Path.StartsWith(scope + "/", StringComparison.Ordinal))
            .Where(f => !AppActions.Actions.Contains(Path.GetFileName(f.Path)) || f.Path.Count(c => c == '/') > 1)
            .Where(f => _textFiles.Contains(Path.GetExtension(f.Path).ToLowerInvariant()) && admits(Path.GetFileName(f.Path)))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

        return await SearchNodesAsync(
            files,
            async (file, token) => ($"/{file.Path}", await File.ReadAllTextAsync(file.Full, token)),
            new FsSearchScan
            {
                Query = query,
                Regex = regex,
                Path = "/" + scope,
                MaxResults = maxResults,
                ContextLines = contextLines,
                OutputMode = outputMode
            },
            ct);
    }

    private static FsResult<FsInfoResult> Info(string path, bool exists, bool? isDirectory) =>
        new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = exists, Path = path, IsDirectory = isDirectory });

    public override async Task<FsResult<FsBlobReadResult>> ReadBlobAsync(string path, long offset, int length, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsBlobReadResult>();
        }

        return await ResolveAsync(path, ct) switch
        {
            AppNode.Action { Name: var action } => ExecutableOnly<FsBlobReadResult>(path, action),
            AppNode.Entry { Full: var full, Base: var root } when File.Exists(full) =>
                new BlobReadTool(root).Run(full, offset, length),
            AppNode.Invalid { Reason: var reason } => Invalid<FsBlobReadResult>(reason),
            _ => NotFound<FsBlobReadResult>(path)
        };
    }

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
        string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        long offset = 0;
        while (true)
        {
            if (!(await ReadBlobAsync(path, offset, BlobReadTool.MaxChunkSizeBytes, ct)).TryGetValue(out var chunk, out var error))
            {
                throw new FileSystemOperationException(error);
            }

            var bytes = Convert.FromBase64String(chunk.ContentBase64);
            if (bytes.Length > 0)
            {
                offset += bytes.Length;
                yield return bytes;
            }

            if (chunk.Eof || bytes.Length == 0)
            {
                yield break;
            }
        }
    }
}