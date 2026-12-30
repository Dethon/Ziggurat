using System.Text;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// The conversation a session belongs to, for its own model to read and search as files, a turn a file: once a summary
// stands for the start of it (CompactedConversation), that is what the summary left out. Read as it is now each time,
// the running turn's finished rounds included, and never written: what changes a conversation is a turn.
public sealed class ConversationFileSystem(Func<Task<IReadOnlyList<ChatMessage>>> line, TimeZoneInfo zone) : FileSystemBackendBase
{
    public const string Name = "conversation";

    public const string Root = "/" + Name;

    // Rides a turn's chat options where its session mounts the conversation, for the summary to say so.
    public const string OptionsKey = "ConversationMounted";

    public override string FilesystemName => Name;

    // Mounted where the session's own tools can do both: the summary names the two.
    public static bool IsOfUseTo(IReadOnlySet<string> fileTools)
    {
        var offers = FileSystemToolFeature.Offers(fileTools);
        return offers(VfsTextSearchTool.Name) && offers(VfsFileReadTool.Name);
    }

    public FileSystemMount Mount => new(Name, Root, DescribeMount)
    {
        Capabilities = [.. FileSystemOperations.SupportedBy(GetType()).Select(o => o.Capability).OfType<string>()],
        TakesBytes = false,
        ReachedByCommands = false
    };

    public override string DescribeMount =>
        "This conversation itself, kept in full: one text file per turn, `0001.md` the first. Read-only, and no other "
        + "conversation is in it. All of it is in front of you already until a summary stands for the start of it: then "
        + "look here for what the summary leaves out.";

    // Whether a call looks into the conversation, by the names the file tools that read give their path.
    public static bool IsLookedInBy(FunctionCallContent call) =>
        new[] { VfsFileReadTool.FilePathParameter, "path", "basePath" }
            .Select(name => call.Arguments?.TryGetValue(name, out var value) is true ? value : null)
            .Select(value => value is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : value as string)
            .Any(path => path?.Trim('/') is { } at && (at == Name || at.StartsWith(Name + "/", StringComparison.Ordinal)));

    public override async Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        await TurnAsync(path) is { } turn
            ? NumberedRead.Paged(path, turn.Text, offset, limit)
            : NotFound<FsReadResult>(path);

    public override async Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
    {
        var turn = await TurnAsync(path);
        return new FsResult<FsInfoResult>.Ok(new FsInfoResult
        {
            Exists = turn is not null || IsRoot(path),
            Path = path,
            IsDirectory = turn is not null ? false : IsRoot(path) ? true : null,
            Size = turn is null ? null : Encoding.UTF8.GetByteCount(turn.Text),
            LastModified = turn?.AskedAt?.UtcDateTime.ToString("O")
        });
    }

    public override async Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct)
    {
        if (!GlobPrologue(basePath, pattern).TryGetValue(out var scope, out var invalid))
        {
            return new FsResult<FsGlobResult>.Err(invalid);
        }

        var turns = scope.DirsOnly ? [] : await TurnsAsync();
        return Glob(pattern, () => [.. turns.Select(turn => turn.FileName).Where(scope.Matches).Select(name => $"/{name}")]);
    }

    public override async Task<FsResult<FsSearchResult>> SearchAsync(
        string query, bool regex, string? path, string? directoryPath, string? filePattern,
        int maxResults, int contextLines, VfsTextSearchOutputMode outputMode, CancellationToken ct)
    {
        if (!CompileFilePattern(filePattern).TryGetValue(out var admits, out var invalid))
        {
            return new FsResult<FsSearchResult>.Err(invalid);
        }

        var scope = path ?? directoryPath ?? "";
        var turns = await TurnsAsync();
        var scoped = turns.Where(turn => IsRoot(scope) || IsAt(turn, scope)).ToList();
        if (scoped.Count == 0 && !IsRoot(scope))
        {
            return NotFound<FsSearchResult>(scope);
        }

        return await SearchNodesAsync(
            scoped.Where(turn => admits(turn.FileName)),
            (turn, _) => ValueTask.FromResult<(string, string?)>(($"/{turn.FileName}", turn.Text)),
            new FsSearchScan
            {
                Query = query,
                Regex = regex,
                Path = scope,
                MaxResults = maxResults,
                ContextLines = contextLines,
                OutputMode = outputMode
            },
            ct);
    }

    public override async Task<FsResult<FsBlobReadResult>> ReadBlobAsync(string path, long offset, int length, CancellationToken ct) =>
        await TurnAsync(path) is { } turn
            ? RangeOf(Encoding.UTF8.GetBytes(turn.Text), offset, length)
            : NotFound<FsBlobReadResult>(path);

    private async Task<IReadOnlyList<ConversationTurn>> TurnsAsync() => ConversationTurns.Of(await line(), zone);

    private async Task<ConversationTurn?> TurnAsync(string path) =>
        IsRoot(path) ? null : (await TurnsAsync()).FirstOrDefault(turn => IsAt(turn, path));

    private static bool IsAt(ConversationTurn turn, string path) => turn.FileName == path.Trim('/');

    private static bool IsRoot(string path) => path.Trim('/').Length == 0;
}