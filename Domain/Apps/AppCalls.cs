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
    // one session, so a page cannot switch a light or create a schedule as often as it loops.
    public static ToolErrorResult WritesCapped(int limit) => ToolError.Result(ToolError.Codes.QuotaExceeded,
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

        // One action file run, `{ path, args }` (RunArguments).
        public const string Run = "run";

        public static readonly IReadOnlyList<string> Reads = [Read, Glob, Info, Search, Query, Blob];

        public static readonly IReadOnlyList<string> Writes = [Create, Edit, Remove, Move, Run];

        public static bool IsRead(string operation) => Reads.Contains(operation, StringComparer.Ordinal);

        public static bool IsWrite(string operation) => Writes.Contains(operation, StringComparer.Ordinal);
    }

    // A run's arguments: the action file's virtual path and its words, each one word whatever it holds,
    // rendered for the mount as one bare action and never read as a command line.
    public static class RunArguments
    {
        public const string Path = "path";
        public const string Args = "args";
    }
}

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