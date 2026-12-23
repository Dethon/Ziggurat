using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// A file tool whose call named a path that is not there, answered with the names that are: which part of the
// path is wrong, and what stands beside it. Told in the hint and never the message, which is kept with the
// metrics. Around every tool rather than in a mount, so each mount lists what the glob tool would list to this
// caller and no more, and the exec bridge, whose commands probe for missing files all day, pays nothing.
internal sealed class NearbyNames : DelegatingAIFunction
{
    private const int MostNames = 10;

    // The arguments that name something already there, and those that name what the call makes, whose
    // directory must be. In the order they are looked at: the first that is missing is the one told.
    private static readonly IReadOnlyDictionary<string, (string[] There, string[] Made)> _paths =
        new Dictionary<string, (string[], string[])>(StringComparer.Ordinal)
        {
            [VfsFileReadTool.Key] = (["filePath"], []),
            [VfsFileShowTool.Key] = (["filePath"], []),
            [VfsTextCreateTool.Key] = ([], ["filePath"]),
            [VfsTextEditTool.Key] = (["filePath"], []),
            [VfsGlobFilesTool.Key] = (["basePath"], []),
            [VfsTextSearchTool.Key] = (["filePath", "directoryPath"], []),
            [VfsMoveTool.Key] = (["sourcePath"], ["destinationPath"]),
            [VfsCopyTool.Key] = (["sourcePath"], ["destinationPath"]),
            [VfsRemoveTool.Key] = (["path"], []),
            [VfsExecTool.Key] = (["path"], []),
            [VfsFileInfoTool.Key] = (["path"], []),
            [VfsQueryTool.Key] = (["path"], [])
        };

    private readonly IVirtualFileSystemRegistry _registry;
    private readonly Func<string, bool> _offered;
    private readonly string[] _there;
    private readonly string[] _made;

    private NearbyNames(AIFunction tool, string key, IVirtualFileSystemRegistry registry, Func<string, bool> offered) : base(tool)
    {
        _registry = registry;
        _offered = offered;
        (_there, _made) = _paths[key];
    }

    public static AIFunction Carried(AIFunction tool, string key, IVirtualFileSystemRegistry registry, Func<string, bool> offered) =>
        new NearbyNames(tool, key, registry, offered);

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var result = await base.InvokeCoreAsync(arguments, cancellationToken);
        if (result is not JsonElement { ValueKind: JsonValueKind.Object } answer
            || !answer.TryGetProperty("errorCode", out var code) || !code.ValueEquals(ToolError.Codes.NotFound)
            || (answer.TryGetProperty("hint", out var own) && own.ValueKind != JsonValueKind.Null)
            || ToolPermission.Of(arguments).Refusal(VfsGlobFilesTool.Name, _offered) is not null
            || await HintAsync(arguments, cancellationToken) is not { } hint)
        {
            return result;
        }

        var hinted = JsonObject.Create(answer)!;
        hinted["hint"] = hint;
        return JsonSerializer.SerializeToElement(hinted);
    }

    private async Task<string?> HintAsync(AIFunctionArguments arguments, CancellationToken ct)
    {
        var looked = _there.Select(name => (Name: name, Above: 0)).Concat(_made.Select(name => (Name: name, Above: 1)));
        foreach (var (name, above) in looked)
        {
            if (CallArguments.Text(arguments, name) is { } path
                && _registry.Resolve(path, arguments).TryGetValue(out var at, out _)
                && await MissingAsync(at, above, ct) is { } hint)
            {
                return hint;
            }
        }

        return null;
    }

    // Up from the path to the first directory that lists anything: the part under it is the one that is
    // missing, unless it is listed there, and then the mount's not-found was about something else.
    private static async Task<string?> MissingAsync(FileSystemResolution at, int above, CancellationToken ct)
    {
        var parts = at.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var depth = parts.Length - 1 - above; depth >= 0; depth--)
        {
            var directory = string.Join('/', parts.Take(depth));
            if (await ListedAsync(at.Backend, directory, ct) is not { } listing)
            {
                return null;
            }

            // A mount of rendered records lists nothing, rather than refusing, for a directory it has not.
            if (listing.Entries.Count == 0)
            {
                continue;
            }

            var names = listing.Entries.Select(NameOf).ToList();
            return names.Any(name => name.TrimEnd('/') == parts[depth])
                ? null
                : Said(at.ToVirtualPath(directory).TrimEnd('/'), parts[depth], names, listing.Truncated || listing.BudgetReached);
        }

        return null;
    }

    private static readonly FsGlobResult _nothing = new() { Entries = [], Truncated = false, Total = 0 };

    // Null where the mount cannot say what is there, or only part of it could. The call has its answer
    // already, so nothing that goes wrong here may take its place.
    private static async Task<FsGlobResult?> ListedAsync(IFileSystemBackend backend, string directory, CancellationToken ct)
    {
        try
        {
            return await backend.GlobAsync(directory, "*", ct) switch
            {
                FsResult<FsGlobResult>.Ok { Value: { Unavailable: null or { Count: 0 } } listing } => listing,
                FsResult<FsGlobResult>.Err { Error.ErrorCode: ToolError.Codes.NotFound } => _nothing,
                _ => null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string Said(string directory, string missing, IReadOnlyList<string> names, bool cutShort)
    {
        var nearest = string.Join(", ", names.OrderByDescending(name => Likeness(name, missing)).ThenBy(name => name, StringComparer.Ordinal).Take(MostNames));
        return names.Count <= MostNames && !cutShort
            ? $"'{directory}' holds no '{missing}', only: {nearest}."
            : $"'{directory}' holds no '{missing}'. The nearest of {(cutShort ? "the first" : "its")} {names.Count} names: {nearest}.";
    }

    // The last part of an entry however its mount spells the rest, a directory's slash kept.
    private static string NameOf(string entry) =>
        entry.TrimEnd('/').Split('/')[^1] + (entry.EndsWith('/') ? "/" : "");

    // How much of two names is the same pairs of letters, in any case: a typo, a word more or another
    // ending leaves most of them.
    private static double Likeness(string name, string other)
    {
        var (these, those) = (Pairs(name), Pairs(other));
        return 2.0 * these.Intersect(those).Count() / Math.Max(1, these.Count + those.Count);
    }

    private static HashSet<string> Pairs(string name)
    {
        var letters = name.ToLowerInvariant();
        return [.. letters.Zip(letters.Skip(1), (one, next) => $"{one}{next}")];
    }
}