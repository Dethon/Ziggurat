using System.Text.Json.Nodes;
using Domain.Tools;

namespace Domain.Apps;

// The app call API's wire, a built app's reads and writes, spelled once for its three ends: the client library a built
// app's page calls (OriginPath on the app's own origin), the apps server that answers it there and
// forwards it, and the agent route that reads and writes (AgentPath, on the deployment's network alone:
// the proxy routes nothing under /internal). An operation is the last path segment; its arguments are the
// file tool's own, by the names the tool takes them, but a run's, which no tool takes (RunArguments).
//
// What the apps server sends the agent: the app (its id, building agent, `reads` and `writes`), believed
// on the apps server's own credential, and the viewer's current `apps` assertion, which alone says who
// reads or writes.
public static class AppCalls
{
    public const string AgentPath = "/internal/app-calls";
    public const string OriginPath = "/_vfs";

    // A check's reads carry, in place of an `apps` assertion, the token the agent signed for the tool call
    // that ran `./check` (to the apps server, naming that call's person), handed back as it came.
    public const string CheckCallTokenHeader = "X-Ziggurat-Check-Call-Token";

    public static string AgentRoute(string operation) => $"{AgentPath}/{operation}";

    // A session past its writes a minute (the apps server's Writes:PerSessionPerMinute): one broken loop is
    // one session, so a page cannot switch a light or create a schedule as often as it loops. A rate, freed
    // within the minute, so `rate_limited` (retryable), never a period's `quota_exceeded`.
    public static ToolErrorResult WritesCapped(int limit) => ToolError.Result(ToolError.Codes.RateLimited,
        $"This page has reached its limit of {limit} writes a minute, so nothing was written.",
        "Show that the app is writing too often; it may write again within the minute.");

    // Each operation is a read, which changes nothing, or a write, which only a path the app's writes
    // cover may have; nothing else is reachable here.
    public static class Operations
    {
        public const string Read = "read";
        public const string Glob = "glob";
        public const string Info = "info";
        public const string Search = "search";
        public const string Query = "query";

        // The file's bytes, whole, up to the bridge's ceiling: an image, a table's Parquet file.
        public const string Blob = "blob";

        // The text create, text edit, remove and move tools' own calls, by those tools' own arguments.
        public const string Create = "create";
        public const string Edit = "edit";
        public const string Remove = "remove";
        public const string Move = "move";

        // One action file run, `{ path, args }`.
        public const string Run = "run";

        // The copy tool's call, which a check's ask may make nowhere and a page never does: no write of the wire's
        // (Writes), since AppWrite plans every write it does not name as a run.
        public const string Copy = "copy";

        public static readonly IReadOnlyList<string> Reads = [Read, Glob, Info, Search, Query, Blob];

        public static readonly IReadOnlyList<string> Writes = [Create, Edit, Remove, Move, Run];

        public static bool IsRead(string operation) => Reads.Contains(operation, StringComparer.Ordinal);

        public static bool IsWrite(string operation) => Writes.Contains(operation, StringComparer.Ordinal);
    }

    // The arguments an operation takes, by the names its file tool takes them; a run's (Path, Args), which no tool
    // takes, are the action file's virtual path and its words, each one word whatever it holds, rendered for the
    // mount as one bare action and never read as a command line.
    public static class Arguments
    {
        public const string FilePath = "filePath";
        public const string Path = "path";
        public const string BasePath = "basePath";
        public const string Pattern = "pattern";
        public const string Offset = "offset";
        public const string Limit = "limit";
        public const string Query = "query";
        public const string DirectoryPath = "directoryPath";
        public const string Regex = "regex";
        public const string FilePattern = "filePattern";
        public const string MaxResults = "maxResults";
        public const string ContextLines = "contextLines";
        public const string OutputMode = "outputMode";
        public const string Sql = "sql";
        public const string MaxRows = "maxRows";
        public const string Content = "content";
        public const string Overwrite = "overwrite";
        public const string CreateDirectories = "createDirectories";
        public const string Edits = "edits";
        public const string OldString = "oldString";
        public const string NewString = "newString";
        public const string ReplaceAll = "replaceAll";
        public const string SourcePath = "sourcePath";
        public const string DestinationPath = "destinationPath";
        public const string Args = "args";
    }

    // Which arguments name a write's paths: the one it changes (a move's or a copy's source) and a move's or a
    // copy's other end. What AppWrite gates, a check lists (AppWriteEntry) and the client library reports.
    public static readonly IReadOnlyDictionary<string, WriteTarget> WriteTargets = new Dictionary<string, WriteTarget>(StringComparer.Ordinal)
    {
        [Operations.Create] = new(Arguments.FilePath, null),
        [Operations.Edit] = new(Arguments.FilePath, null),
        [Operations.Remove] = new(Arguments.Path, null),
        [Operations.Move] = new(Arguments.SourcePath, Arguments.DestinationPath),
        [Operations.Copy] = new(Arguments.SourcePath, Arguments.DestinationPath),
        [Operations.Run] = new(Arguments.Path, null)
    };

    // A body is one JSON object of the operation's arguments, this large at most. A read's arguments are a path, a
    // pattern or a statement, a run's a path and its words: small. A body larger is never held, so this bounds a
    // create's content and an edit's edits too, as the apps skill says.
    public const int MaxArgumentBytes = 64 * 1024;

    // A run's words as a page or a model sent them: none given is none, and null for anything but a list of strings.
    public static IReadOnlyList<string>? Words(JsonNode? args) => args switch
    {
        null => [],
        JsonArray words when words.All(w => w is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String) =>
            [.. words.Select(w => w!.GetValue<string>())],
        _ => null
    };
}

// The argument naming a write's path, and the one naming its other end where it has one.
public sealed record WriteTarget(string Path, string? Destination);

// One read or write as the apps server forwards it.
public sealed record AppCallRequest
{
    public required AppCallScope App { get; init; }
    public JsonObject Arguments { get; init; } = [];
}

// The app a read or write is for, as the apps server keeps it: never the page's word.
public sealed record AppCallScope
{
    public required string Id { get; init; }

    // The household agent whose turn created the app, whose mounts and whitelist it reads and writes through.
    public required string Agent { get; init; }

    // The manifest's mount points (`/sugary`), of the origin the page is on.
    public IReadOnlyList<string> Reads { get; init; } = [];

    // The manifest's write patterns (`/ha/light.*/turn_*`), of the origin the page is on.
    public IReadOnlyList<string> Writes { get; init; } = [];
}