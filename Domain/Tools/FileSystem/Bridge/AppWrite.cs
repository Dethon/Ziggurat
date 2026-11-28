using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;

namespace Domain.Tools.FileSystem.Bridge;

// One write of a built app's, through the bridge's meaning layer, AppRead's sibling over the same VfsCall:
// a run is the bridge's action call (VfsCall.ActionAsync), one bare action of the page's words on the
// action's directory, answered with what the action printed and how it ended, as a sandbox script's run
// is. Allowed only where the call would run unasked (VfsCall's gate: exec offered and whitelisted) and only
// at a path one of the app's write patterns covers (`writes`: its manifest's, no more than an owner
// approved while the household shares it).
// `offline`: the household's own servers the agent names that this build did not reach.
// `byCheck`: the write came on a check's call token, never a viewer's assertion — the agent's own word,
// from what it verified, never the page's or the apps server's. A check presses every button its page has,
// once a viewport, so it writes nothing: its arguments, grant and mount are judged, then it is refused
// before the bridge's own gate (exec offered and unasked) is asked, which only running asks.
public sealed class AppWrite(VfsCall call, IReadOnlyList<string> writes, IReadOnlyList<string> offline, bool byCheck)
{
    public async Task<AppReadAnswer> RunAsync(string operation, JsonObject arguments, CancellationToken ct)
    {
        if (!AppReads.Operations.Writes.Contains(operation))
        {
            return AppReadAnswer.Refused(AppRefusals.NoOperation(operation));
        }

        string path;
        IReadOnlyList<string> args;
        try
        {
            path = ActionPath(AppArguments.Required(arguments, AppReads.RunArguments.Path));
            args = AppArguments.Words(arguments, AppReads.RunArguments.Args);
        }
        catch (ArgumentException ex)
        {
            return AppReadAnswer.Refused(ToolError.Result(ToolError.CodeFor(ex), ex.Message));
        }

        if ((Uncovered(path) ?? AppRefusals.Unmounted(call, path, offline, "Run it again once it is back; nothing ran.")) is { } refusal)
        {
            return AppReadAnswer.Refused(refusal);
        }

        if (byCheck)
        {
            return AppReadAnswer.Refused(ToolError.PermissionDenied(
                $"A check writes nothing, so {path} did not run.",
                "Try the write in the app yourself, on its preview or published origin; a check shows only that it was asked."));
        }

        return await call.ActionAsync(path, args, ct) switch
        {
            BridgeAnswer<BridgeActionResult>.Ok { Value: var ran } => AppReadAnswer.Of(new JsonObject
            {
                ["stdout"] = ran.Stdout,
                ["stderr"] = ran.Stderr,
                ["exitCode"] = ran.ExitCode
            }),
            BridgeAnswer<BridgeActionResult>.Refused { Error: { } error } => AppReadAnswer.Refused(error),
            _ => throw new InvalidOperationException("A refused run carries its envelope.")
        };
    }

    // An action file's path as the patterns judge it: absolute, a mount and the action's name at least, no
    // empty, `.` or `..` segment — `**` and a mount point alone match anything after them, so a path that
    // climbs would pass a grant for somewhere it never ends up — and a name that is one word to a mount's
    // tokenizer, so nothing of the path reaches the action as words of its own.
    private static string ActionPath(string path)
    {
        var segments = path.StartsWith('/') ? path[1..].Split('/') : [];
        return segments.Length >= 2
               && segments.All(s => s is not ("" or "." or "..") && !s.Contains('\\') && !s.Any(char.IsControl))
               && BareAction.IsName(segments[^1])
            ? path
            : throw new ArgumentException(
                $"{AppReads.RunArguments.Path} '{path}' is no action file's path: an absolute virtual path such as "
                + "/ha/light.kitchen/turn_on, its mount first and the action's name last, with no empty, . or .. segment.");
    }

    // Covered as each pattern spells it (case and all); a pattern naming a mount point alone, everything
    // under it. A pattern the manifest's rule would refuse covers nothing, wherever it came from.
    private ToolErrorResult? Uncovered(string path) =>
        writes.Where(AppManifest.IsWritePattern).Any(pattern => Covers(pattern, path))
            ? null
            : ToolError.PermissionDenied(
                $"{path} is outside what this app writes: it is granted {(writes.Count == 0 ? "no writes" : string.Join(", ", writes))}.",
                "Cover the path with a pattern in the manifest's writes and publish the app again. A shared app writes only "
                + "what an owner approved.");

    private static bool Covers(string pattern, string path) =>
        pattern.IndexOf('/', 1) < 0
            ? path.StartsWith(pattern + "/", StringComparison.Ordinal)
            : GlobRegex.CompileMatcher(pattern, ignoreCase: false)(path);
}