using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class VfsTextSearchTool(IVirtualFileSystemRegistry registry)
{
    public const string Key = "search";
    public const string Name = "text_search";

    // The two walk budgets are not described here: the result that hits one explains it, in the
    // `hint` below, so a request pays for the paragraph only on the turn it is true.
    public const string ToolDescription = """
        Searches for text across the files of a directory, or within a single file, and returns
        the matches with line numbers and context. `truncated` means maxResults was reached.
        A long line is cut around its match, with "..." where it was cut.
        """;

    public async Task<JsonNode> RunAsync(
        [Description("Text or regex pattern to search for")]
        string query,
        [Description("Virtual path to search: a directory, and all under it, or a single file")]
        string path,
        [Description("Treat query as regex pattern (default: false)")]
        bool regex = false,
        [Description("Glob pattern to filter files (e.g., *.md)")]
        string? filePattern = null,
        [Description("Maximum number of matches to return (default: 50)")]
        int maxResults = 50,
        [Description("Lines of context around each match (default: 1)")]
        int contextLines = 1,
        [Description("Return full content with context, or just the matching file paths")]
        VfsTextSearchOutputMode outputMode = VfsTextSearchOutputMode.Content,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Resolve(path, arguments).TryGetValue(out var at, out var unresolved))
        {
            return unresolved.ToNode();
        }

        var file = await IsFileAsync(at, cancellationToken);
        var result = await at.Backend.SearchAsync(
            query, regex, file ? at.RelativePath : null, file ? null : at.RelativePath, filePattern,
            maxResults, contextLines, outputMode, cancellationToken);
        return WithHint(Normalize(result, path, at));
    }

    // A mount takes a file and a directory apart, on a wire an outpost may be older on than this, so the mount is
    // asked which the path is; the model is not, which with an argument for each named neither often enough. Where
    // the mount cannot say, a directory, and its own answer to that stands.
    private static async Task<bool> IsFileAsync(FileSystemResolution at, CancellationToken ct) =>
        at.RelativePath.Trim('/').Length > 0
        && await at.Backend.InfoAsync(at.RelativePath, ct) is FsResult<FsInfoResult>.Ok { Value: { Exists: true, IsDirectory: false } };

    // Said only when true, and said beside the numbers the model would otherwise have to read
    // against each other: a walk that stopped before the tree ended, and — the case no flag alone
    // can explain — a large scan that read no file at all, which is a filePattern that excluded
    // everything rather than an empty directory.
    private static JsonNode WithHint(FsResult<FsSearchResult> result)
    {
        var node = result.ToNode();
        if (result is FsResult<FsSearchResult>.Ok { Value: { BudgetReached: true } search })
        {
            node["hint"] = search.FilesSearched == 0
                ? $"The walk enumerated {search.EntriesScanned:N0} entries and read none of them before stopping: "
                  + "filePattern excluded every file it met. Widen filePattern, or give the path where "
                  + "the files are."
                : $"The walk stopped after {search.EntriesScanned:N0} entries and {search.FilesSearched:N0} files "
                  + "read, before the tree ended, so matches deeper in it are not here: give a "
                  + "narrower path, or tighten filePattern, for the rest.";
        }

        if (result is FsResult<FsSearchResult>.Ok { Value.Unavailable: { Count: > 0 } away })
        {
            UnionFileSystem.SayAway(node, away, "search");
        }

        return node;
    }

    // Both halves of the invariant in one place. The caller named the scope, so it is echoed; the
    // hits are the backend's own and are translated. Without this the obvious next call, feeding a
    // hit to file_read, came back "No filesystem mounted".
    private static FsResult<FsSearchResult> Normalize(
        FsResult<FsSearchResult> result, string virtualPath, FileSystemResolution resolution) =>
        result.Map(search => search with
        {
            Path = virtualPath,
            Results = search.Results
                .Select(r => r with { File = resolution.ToVirtualPath(r.File) })
                .ToList()
        });
}