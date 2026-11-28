using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem.Bridge;

// One write of a built app's, through the bridge's meaning layer, AppRead's sibling over the same VfsCall:
// a create, edit, remove or move is the file tool's own call (VfsCall.ToolAsync), by the tool's own
// arguments and answered with the tool's own result, as AppRead's reads are; a run is the bridge's action
// call (VfsCall.ActionAsync), one bare action of the page's words on the action's directory, answered with
// what the action printed and how it ended, as a sandbox script's run is. Allowed only where the call would
// run unasked (VfsCall's gate: the tool offered and whitelisted) and only at paths one of the app's write
// patterns covers (`writes`: its manifest's, no more than an owner approved while the household shares it)
// — a move's both ends.
// `offline`: the household's own servers the agent names that this build did not reach.
// `byCheck`: the write came on a check's call token, never a viewer's assertion — the agent's own word,
// from what it verified, never the page's or the apps server's. A check presses every button its page has,
// once a viewport, so its writes are validated no-ops: everything a real write is judged by — its arguments,
// grant and mounts, the call's own gate (VfsCall.Admit, AdmitAction) and what the target must be
// (MockedWrite) — and then nothing is made, answered as the tool would answer with `mocked: true`.
public sealed class AppWrite(VfsCall call, IReadOnlyList<string> writes, IReadOnlyList<string> offline, bool byCheck)
{
    public async Task<AppReadAnswer> RunAsync(string operation, JsonObject arguments, CancellationToken ct)
    {
        if (!AppReads.Operations.Writes.Contains(operation))
        {
            return AppReadAnswer.Refused(AppRefusals.NoOperation(operation));
        }

        // Only reading the arguments is the caller's to get wrong, and every way of getting them wrong is an
        // ArgumentException; a fault past them is the fault it is.
        Planned write;
        try
        {
            write = Plan(operation, arguments, ct);
        }
        catch (ArgumentException ex)
        {
            return AppReadAnswer.Refused(ToolError.Result(ToolError.CodeFor(ex), ex.Message));
        }

        var again = operation == AppReads.Operations.Run
            ? "Run it again once it is back; nothing ran."
            : "Write again once it is back; nothing was written.";
        if ((write.Paths.Select(Uncovered).FirstOrDefault(r => r is not null)
             ?? write.Paths.Select(path => AppRefusals.Unmounted(call, path, offline, again)).FirstOrDefault(r => r is not null)) is { } refusal)
        {
            return AppReadAnswer.Refused(refusal);
        }

        return await (byCheck ? write.Mock() : write.Run());
    }

    // The paths a write changes, by the arguments the tool takes them in, the tool's own call on them, and
    // that call judged and made nowhere.
    private Planned Plan(string operation, JsonObject arguments, CancellationToken ct)
    {
        switch (operation)
        {
            case AppReads.Operations.Create:
                {
                    var filePath = FilePath(arguments, "filePath");
                    var content = AppArguments.Required(arguments, "content");
                    var overwrite = AppArguments.Flag(arguments, "overwrite") ?? false;
                    var createDirectories = AppArguments.Flag(arguments, "createDirectories") ?? true;
                    return Tool([filePath], VfsTextCreateTool.Name, (registry, caller) =>
                            new VfsTextCreateTool(registry).RunAsync(filePath, content, overwrite, createDirectories, caller, ct),
                        at => MockedWrite.CreateAsync(at[0], filePath, content, overwrite, ct));
                }
            case AppReads.Operations.Edit:
                {
                    var filePath = FilePath(arguments, "filePath");
                    var edits = AppArguments.Edits(arguments, "edits");
                    return Tool([filePath], VfsTextEditTool.Name, (registry, caller) =>
                            new VfsTextEditTool(registry).RunAsync(filePath, edits, caller, ct),
                        at => MockedWrite.EditAsync(at[0], filePath, edits, call.MaxFileBytes, ct));
                }
            case AppReads.Operations.Remove:
                {
                    var path = FilePath(arguments, "path");
                    return Tool([path], VfsRemoveTool.Name, (registry, caller) => new VfsRemoveTool(registry).RunAsync(path, caller, ct),
                        at => MockedWrite.RemoveAsync(at[0], path, ct));
                }
            case AppReads.Operations.Move:
                {
                    var sourcePath = FilePath(arguments, "sourcePath");
                    var destinationPath = FilePath(arguments, "destinationPath");
                    var overwrite = AppArguments.Flag(arguments, "overwrite") ?? false;
                    var createDirectories = AppArguments.Flag(arguments, "createDirectories") ?? true;
                    return Tool([sourcePath, destinationPath], VfsMoveTool.Name, (registry, caller) =>
                            new VfsMoveTool(registry).RunAsync(sourcePath, destinationPath, overwrite, createDirectories, caller, ct),
                        at => MockedWrite.MoveAsync(at[0], sourcePath, destinationPath, ct));
                }
            default:
                {
                    var path = ActionPath(AppArguments.Required(arguments, AppReads.RunArguments.Path));
                    var args = AppArguments.Words(arguments, AppReads.RunArguments.Args);
                    return new Planned([path],
                        async () => await call.ActionAsync(path, args, ct) switch
                        {
                            BridgeAnswer<BridgeActionResult>.Ok { Value: var ran } => AppReadAnswer.Of(Ran(ran)),
                            BridgeAnswer<BridgeActionResult>.Refused { Error: { } error } => AppReadAnswer.Refused(error),
                            _ => throw new InvalidOperationException("A refused run carries its envelope.")
                        },
                        async () => !call.AdmitAction(path).TryGetValue(out var action, out var refused)
                            ? AppReadAnswer.Refused(refused)
                            : await MockedWrite.RunAsync(action, path, ct) is { } missing
                                ? AppReadAnswer.Refused(missing)
                                : AppReadAnswer.Of(Ran(new BridgeActionResult("", "", 0), mocked: true)));
                }
        }
    }

    // What an action printed and how it ended, as the bridge's route spells it; a check's run is one that
    // printed nothing and ended well, said to be mocked.
    private static JsonObject Ran(BridgeActionResult ran, bool mocked = false)
    {
        var answer = new JsonObject { ["stdout"] = ran.Stdout, ["stderr"] = ran.Stderr, ["exitCode"] = ran.ExitCode };
        if (mocked)
        {
            answer["mocked"] = true;
        }

        return answer;
    }

    private Planned Tool(
        IReadOnlyList<string> paths, string toolName, Func<IVirtualFileSystemRegistry, AIFunctionArguments, Task<JsonNode>> run,
        Func<IReadOnlyList<FileSystemResolution>, Task<JsonNode>> mock) =>
        new(paths,
            async () => AppReadAnswer.Of(await call.ToolAsync(paths, toolName, run)),
            async () => AppReadAnswer.Of(call.Admit(paths, toolName).TryGetValue(out var at, out var refused)
                ? await mock(at)
                : refused.ToNode()));

    // A write's paths, its tool's own call, and that call judged and made nowhere (a check's).
    private sealed record Planned(IReadOnlyList<string> Paths, Func<Task<AppReadAnswer>> Run, Func<Task<AppReadAnswer>> Mock);

    // A path as the patterns judge it: absolute, a mount and a name under it at least, no empty, `.` or
    // `..` segment — `**` and a mount point alone match anything after them, so a path that climbs would
    // pass a grant for somewhere it never ends up.
    private static bool IsWritablePath(string path)
    {
        var segments = path.StartsWith('/') ? path[1..].Split('/') : [];
        return segments.Length >= 2
               && segments.All(s => s is not ("" or "." or "..") && !s.Contains('\\') && !s.Any(char.IsControl));
    }

    private static string FilePath(JsonObject arguments, string name)
    {
        var path = AppArguments.Required(arguments, name);
        return IsWritablePath(path)
            ? path
            : throw new ArgumentException(
                $"{name} '{path}' is no path an app writes: an absolute virtual path such as /notes/lists/shopping.md, "
                + "its mount first, with no empty, . or .. segment.");
    }

    // An action file's path: a writable path whose name is one word to a mount's tokenizer, so nothing of the
    // path reaches the action as words of its own.
    private static string ActionPath(string path) =>
        IsWritablePath(path) && BareAction.IsName(path[(path.LastIndexOf('/') + 1)..])
            ? path
            : throw new ArgumentException(
                $"{AppReads.RunArguments.Path} '{path}' is no action file's path: an absolute virtual path such as "
                + "/ha/light.kitchen/turn_on, its mount first and the action's name last, with no empty, . or .. segment.");

    // Covered as each pattern spells it (case and all); a pattern naming a mount point alone, everything
    // under it. A pattern the manifest's rule would refuse covers nothing, wherever it came from. A covered
    // directory is removed or moved whole, what lies under it included.
    private ToolErrorResult? Uncovered(string path) =>
        writes.Where(AppManifest.IsWritePattern).Any(pattern => Covers(pattern, path))
            ? null
            : ToolError.PermissionDenied(
                $"{path} is outside what this app writes: it is granted {(writes.Count == 0 ? "no writes" : string.Join(", ", writes))}.",
                "Cover the path with a pattern in the manifest's writes and publish the app again. While the household shares "
                + "the app as a space, a pattern beyond what an owner approved, as written, waits on an owner approving it on the "
                + "spaces page.");

    internal static bool Covers(string pattern, string path) =>
        pattern.IndexOf('/', 1) < 0
            ? path.StartsWith(pattern + "/", StringComparison.Ordinal)
            : GlobRegex.CompileMatcher(pattern, ignoreCase: false)(path);
}