using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Asks;
using McpServerApps.Background;
using McpServerApps.Checks;
using McpServerApps.Publishing;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

// An app's action files, the closed catalog the apps mount runs in an app's directory (as /timers' and
// /schedules' are): ./publish, ./history, ./rollback and ./check, each answered as a command's exit and
// output, never a shell. The mount resolves the app and the action; what each does is here.
public sealed class AppActions(
    BuiltAppStore store, AppChecks checks, AskModels models, AppErrorLog errors, string appsDomain, int maxScriptBytes)
{
    public const string Publish = "publish";
    public const string History = "history";
    public const string Rollback = "rollback";
    public const string Check = "check";

    public static readonly IReadOnlyList<string> Actions = [Publish, History, Rollback, Check];

    // The app's own assertions (`checks/*.js` in its working tree), each run inside the page.
    public const string AssertionsDirectory = "checks";

    // What a check's page and script start with of a viewer's settings, where the app says.
    public const string SettingsFile = AssertionsDirectory + "/settings.json";

    // Viewports a check may ask for, and how large: a screenshot is one image the model is shown.
    private const int MaxViewports = 4;
    private const int MinViewportSide = 240;
    private const int MaxViewportSide = 3840;

    // How many files a publish names of each thing it says of the checks.
    private const int MaxNamedFiles = 5;

    public static string Describe =>
        $"Run an app's action in its directory: ./{Publish} commits the working tree and serves it, answering "
        + "the app's link (refused while a served page loads outside code without an exact version and integrity hash); "
        + $"./{History} [--limit N] lists its commits, the served one marked; ./{Rollback} <rev> "
        + $"serves an earlier commit without rewriting history; ./{Check} [--viewport WxH]... [--path /route] [--only <file>.js]... [--parallel N] opens "
        + "the preview in a headless browser as the person (a phone and a desktop unless named), runs each "
        + $"{AssertionsDirectory}/*.js in the page (an async function body: returning passes, throwing fails; with --parallel, N at once, each in "
        + "a fresh page of its own; with --failed in place of --only, those alone that have not passed as they are now; with "
        + $"{CheckRefusals.Flag} {string.Join('|', CheckRefusals.Kinds)}, every such call answered as a household that does not answer, and only --only's files) and "
        + $"writes one PNG per viewport (another, -after, once its assertions ran) and report.json (console, failed requests, policy violations, an "
        + $"accessibility snapshot, assertions) to {AppsFileSystem.ChecksOutput}/latest/. Not a shell — anything else returns exit 127.";

    // Who runs an action, as the mount's call carries it: the turn's agent (named in a publish's commit),
    // the call's household (asked what of a publish waits on an owner) and the call's own token (what a
    // check reads as).
    public sealed record Caller(string? AgentId, ICallHousehold? Household, string? CallToken);

    // `action` as the command named it, without its `./`; `cwd` the directory exec ran in, answered back.
    public async Task<FsResult<FsExecResult>> RunAsync(
        BuiltApp app, string cwd, string action, IReadOnlyList<string> args, Caller caller, CancellationToken ct) =>
        action switch
        {
            Publish when args.Count == 0 => await PublishAsync(app, cwd, caller, ct),
            Publish => Exec(cwd, "", $"{Publish} takes no arguments: it commits the whole working tree and serves it.", 2),
            History => await HistoryAsync(app, cwd, args, ct),
            Rollback when args is [var revision] => await RollbackAsync(app, cwd, revision, caller, ct),
            Rollback => Exec(cwd, "", $"usage: ./{Rollback} <rev> — a commit from ./{History}.", 2),
            Check => await CheckAsync(app, cwd, args, caller, ct),
            _ => Exec(cwd, "", BareAction.NotFound(action, Actions), BareAction.NotFoundExit)
        };

    // The publish itself runs one at a time per household; what of it waits on an owner is asked after, of
    // the household's spaces, so no other publish waits on the accounts service.
    private async Task<FsResult<FsExecResult>> PublishAsync(BuiltApp app, string cwd, Caller caller, CancellationToken ct)
    {
        // Judged before the household's turn, as what waits on an owner is asked after it: the model may
        // need the accounts service's word. The turn publishes only the model that was judged.
        var judged = await JudgedModelAsync(app, caller, ct);
        var (result, served) = await store.OneAtATimeAsync(app.HouseholdId, async () =>
        {
            var repository = store.Repository(app);
            var manifestPath = Path.Combine(repository.WorkTree, AppManifest.FileName);
            if (!File.Exists(manifestPath))
            {
                return (Exec(cwd, "", $"nothing published: {AppManifest.FileName} is missing.", 1), null);
            }

            AppManifest manifest;
            switch (AppManifest.Parse(await File.ReadAllTextAsync(manifestPath, ct)))
            {
                case AppManifestParse.Refused { Problems: var problems }:
                    return (Exec(cwd, "", $"nothing published: {AppManifest.FileName} breaks its rules:\n- {string.Join("\n- ", problems)}", 1), null);
                case AppManifestParse.Valid { Manifest: var valid } when !Directory.Exists(Path.Combine(repository.WorkTree, valid.Root)):
                    return (Exec(cwd, "", $"nothing published: the root '{valid.Root}' the manifest serves is not a directory of the app.", 1), null);
                case AppManifestParse.Valid { Manifest: var valid }:
                    manifest = valid;
                    break;
                default:
                    throw new InvalidOperationException("A manifest is either valid or refused.");
            }

            if (IconProblem(app, Path.Combine(repository.WorkTree, manifest.Root), manifest) is { } icon)
            {
                return (Exec(cwd, "", $"nothing published: {icon}", 1), null);
            }

            if (await BackgroundProblemAsync(repository, manifest, ct) is { } background)
            {
                return (Exec(cwd, "", $"nothing published: {background}", 1), null);
            }

            if (await InstructionsProblemAsync(repository, manifest, ct) is { } instructions)
            {
                return (Exec(cwd, "", $"nothing published: {instructions}", 1), null);
            }

            // The model the manifest names is the one its asks are answered on only where the agent may switch
            // to it; any other the agent answers on its own model, telling nobody who builds.
            if (!string.Equals(manifest.Model, judged.Model, StringComparison.Ordinal))
            {
                return (Exec(cwd, "", $"nothing published: {AppManifest.FileName} changed while it was being published. Publish again.", 1), null);
            }

            if (judged.Verdict.Problem is { } model)
            {
                return (Exec(cwd, "", $"nothing published: {model}", 1), null);
            }

            var pinning = await OutsideCodePinning.CheckRootAsync(Path.Combine(repository.WorkTree, manifest.Root), ct);
            if (pinning.Problems.Count > 0)
            {
                return (Exec(cwd, "", $"nothing published: outside code must be pinned by an exact version and its integrity hash:\n- {string.Join("\n- ", pinning.Problems)}", 1), null);
            }

            var committed = await repository.CommitAllAsync($"Publish from a turn of {caller.AgentId ?? app.BuildingAgent}", ct);
            var head = (await repository.HeadAsync(ct))!;
            var commit = await repository.ResolveAsync(head, ct);
            // Asked before the new version is served, of the one it replaces: once served, nothing was met on it yet.
            var met = await MetAsync(app, head == app.PublishedCommit ? "the served version" : "the version this replaced", ct);
            // What passed is what the served policy loads, recorded with the commit so serving parses nothing.
            await store.SaveAsync(store.Serving(app, head) with
            {
                Pinned = new Dictionary<string, PinnedCode>(app.Pinned) { [head] = pinning.Pinned }
            }, ct);
            var link = BuiltAppId.Link(app.Slug, app.Id, appsDomain);
            return (Exec(cwd, (committed is null
                ? $"nothing changed since {commit!.Short}; serving it at {link}\n"
                : $"published {commit!.Short}; the app is served at {link}\n") + met + await StandingAsync(app, repository, head, ct), "", 0),
                (AppManifest?)manifest);
        }, ct);

        return served is not null && result is FsResult<FsExecResult>.Ok { Value: var answer }
            ? new FsResult<FsExecResult>.Ok(answer with { Stdout = answer.Stdout + await WaitingOnAnOwnerAsync(app, served, caller.Household, ct) })
            : result;
    }

    // How the app's checks stand on the commit now served, said and never waited on: which an edit touches is not
    // known, so all are stale after one, and a person may want the app as it is. Nothing where it has none.
    private async Task<string> StandingAsync(BuiltApp app, AppRepository repository, string commit, CancellationToken ct)
    {
        var assertions = await AssertionsAsync(repository.WorkTree, ct);
        if (assertions.Count == 0)
        {
            return "";
        }

        var (settings, problem) = await checks.SettingsAsync(app, SettingsFile, ct);
        var standing = await checks.StandingAsync(
            app, assertions, problem is null ? settings : "", AppCode.Of(await repository.FilesOfAsync(commit, ct)), ct);
        var all = assertions.Count;
        string of(IReadOnlyList<string> files) => files.Count < all ? $"{files.Count} of its {all} checks" : all == 1 ? "its one check" : $"its {all} checks";
        static string named(IReadOnlyList<string> files) =>
            Listed([.. files.Take(MaxNamedFiles), .. files.Count > MaxNamedFiles ? [$"{files.Count - MaxNamedFiles} more"] : (string[])[]]);
        static string names(IReadOnlyList<string> files) => named([.. files.Select(file => file[(AssertionsDirectory.Length + 1)..])]);
        return (standing.Passed.Count == all ? $"{of(standing.Passed)} passed on this version\n" : "")
               + (standing.Failed.Count > 0 ? $"{of(standing.Failed)} failed on this version: {names(standing.Failed)}\n" : "")
               + (standing.Stale.Count > 0
                   ? $"{of(standing.Stale)} last ran before {(standing.ChangedSince.Count > 0 ? named(standing.ChangedSince) : "the app")} changed: "
                     + $"nothing says {(standing.Stale.Count == 1 ? "it passes" : "they pass")} on this version\n"
                   : "")
               + (standing.NeverRun.Count > 0
                   ? $"{of(standing.NeverRun)} {(standing.NeverRun.Count == 1 ? "has never run as it is" : "have never run as they are")} now: {names(standing.NeverRun)}\n"
                   : "");
    }

    // The app's own assertions as its tree holds them now, in the order a check runs them.
    private static async Task<IReadOnlyList<CheckAssertion>> AssertionsAsync(string tree, CancellationToken ct)
    {
        var directory = Path.Combine(tree, AssertionsDirectory);
        return Directory.Exists(directory)
            ? await Task.WhenAll(Directory.EnumerateFiles(directory, "*.js")
                .Order(StringComparer.Ordinal)
                .Select(async file => new CheckAssertion($"{AssertionsDirectory}/{Path.GetFileName(file)}", await File.ReadAllTextAsync(file, ct))))
            : [];
    }

    // What people met on the version being served since it was (AppErrorLog), said by a publish and a check
    // unasked: three apps on prod had errors newer than their last publish that no turn had read (2026-12-20).
    // Kinds and times alone: the words are the page's, read in the file, which says whose each is.
    private async Task<string> MetAsync(BuiltApp app, string version, CancellationToken ct)
    {
        if (app.PublishedCommit is not { } served
            || (app.ServedSince ?? (await store.Repository(app).ResolveAsync(served, ct))?.At) is not { } since
            || await errors.PublishedSinceAsync(app, since, ct) is not { Entries: { Count: > 0 } met, MayBeMore: var more })
        {
            return "";
        }

        var kinds = met.GroupBy(entry => entry.Kind)
            .OrderByDescending(kind => kind.Count()).ThenBy(kind => kind.Key, StringComparer.Ordinal)
            .Select(kind => $"{kind.Count()} {kind.Key}");
        return $"people met {(more ? "at least " : "")}{Count(met.Count, "runtime error")} on {version} ({string.Join(", ", kinds)}; "
               + $"the newest at {met.Max(entry => entry.Time).UtcDateTime:yyyy-MM-dd HH:mm}Z): read /{app.Slug}/{AppsFileSystem.ErrorsOutput}\n";
    }

    // The icon the manifest names is what the published origin will install with: a file under the served
    // root (never a link, which would serve whatever it points at), and an SVG drawing.
    private static string? IconProblem(BuiltApp app, string root, AppManifest manifest)
    {
        if (manifest.Icon is not { } icon)
        {
            return null;
        }

        var file = Path.Combine(root, AppIcon.Relative(icon));
        if (!File.Exists(file) || new FileInfo(file).LinkTarget is not null)
        {
            return $"the icon {icon} is not a file the app serves: put the SVG at /{string.Join('/', new[] { app.Slug, manifest.Root, AppIcon.Relative(icon) }.Where(part => part.Length > 0))} "
                   + "(under the served root), or name the one it has.";
        }

        return AppIcon.IsDrawing(File.ReadAllBytes(file))
            ? null
            : $"the icon {icon} is not an SVG drawing: a whole <svg> document of the SVG namespace, at most {AppIcon.MaxBytes / 1024} KiB.";
    }

    // The background script the manifest names is read from the commit at each run, as it is here.
    private async Task<string?> BackgroundProblemAsync(AppRepository repository, AppManifest manifest, CancellationToken ct) =>
        manifest.Background is { Script: var path }
        && AppBackground.ReadScript(path, await repository.TreeFileAsync(path, maxScriptBytes + 1, ct), maxScriptBytes)
            is AppScriptRead.Refused { Problem: var problem }
            ? problem
            : null;

    // The instructions the manifest names are what its asks are answered with: a file the commit will hold
    // (never a link, which commits as one and reads as its target's name), read as an ask would read it.
    private static async Task<string?> InstructionsProblemAsync(AppRepository repository, AppManifest manifest, CancellationToken ct) =>
        manifest.Instructions is { } path
        && AppAsks.ReadInstructions(path, await repository.TreeFileAsync(path, AppAsks.MaxInstructionsBytes + 1, ct))
            is AppInstructionsRead.Refused { Problem: var problem }
            ? problem
            : null;

    // The model the working tree's manifest names now, and whether its asks would be answered on it; of a
    // manifest that is missing or breaks its rules, which the publish refuses for that, none.
    private async Task<(string? Model, AskModel Verdict)> JudgedModelAsync(BuiltApp app, Caller caller, CancellationToken ct)
    {
        var manifestPath = Path.Combine(store.Repository(app).WorkTree, AppManifest.FileName);
        return File.Exists(manifestPath)
               && AppManifest.Parse(await File.ReadAllTextAsync(manifestPath, ct)) is AppManifestParse.Valid { Manifest: var manifest }
            ? (manifest.Model, await models.OfAsync(app, manifest, caller.Household, ct))
            : (null, AskModel.Offered.Instance);
    }

    // While the household shares the app as a space, its published origin is granted no more than an owner
    // approved: what the served manifest asks beyond that is named, for the agent to tell its person, since
    // nothing else tells the author it is not granted. Nothing is said of an app nobody shares, or one asking
    // no more; spaces that cannot be read say the check could not be made, and the publish stands.
    private async Task<string> WaitingOnAnOwnerAsync(BuiltApp app, AppManifest served, ICallHousehold? household, CancellationToken ct)
    {
        if (household is null)
        {
            return "";
        }

        var sharing = await AppSharing.OfAsync(household, app, ct);
        if (sharing is not AppSharing.Read { SharedAs: var space })
        {
            return "whether the household's owners approved what it reads, talks to, asks with and writes could not be checked just now: while the "
                   + "household shares the app as a space, it is granted no more than they approved\n";
        }

        if (space is null || AppReach.Of(served).Beyond(space.Approved) is not { IsEmpty: false } beyond)
        {
            return "";
        }

        var asked = beyond.Reads.Select(read => $"reading {read}")
            .Concat(beyond.Connect.Select(origin => $"talking to {origin}"))
            .Concat(beyond.Asks.Select(server => $"its asks using {server}"))
            .Concat(beyond.Writes.Select(pattern => $"writing {pattern}"));
        return $"the household shares it as the space '{space.Name}', and an owner has not approved all it now asks: until one "
               + $"approves it on the spaces page, it is not granted {string.Join(", ", asked)} — for anyone, you included. "
               + "Tell the person, so they can ask an owner\n";
    }

    // The preview checked in the server's browser as the person whose turn this is, on this call's own
    // token, which the agent believes for that person's reads while the check runs.
    private async Task<FsResult<FsExecResult>> CheckAsync(BuiltApp app, string cwd, IReadOnlyList<string> args, Caller caller, CancellationToken ct)
    {
        if (CheckArguments(args, checks.MaxParallel) is not { Viewports: var viewports, Path: var route, Only: var only, Parallel: var parallel } asked)
        {
            return Exec(cwd, "",
                $"usage: ./{Check} [--viewport WxH]... [--path /route] [--only <file>.js]... | --failed [--parallel N] "
                + $"[{CheckRefusals.Flag} {string.Join('|', CheckRefusals.Kinds)}]... — at most {MaxViewports} viewports, each side "
                + $"{MinViewportSide} to {MaxViewportSide}; the route starts with /; --only names files in {AssertionsDirectory}/, and "
                + $"--failed runs in their place the files that have not passed as they are now; --parallel is 1 to {checks.MaxParallel}; "
                + $"{CheckRefusals.Flag} answers every call of that kind as a household that does not answer, runs only the files --only names, "
                + "and is never beside --failed.", 2);
        }

        if (caller.CallToken is not { } callToken || caller.Household is not { } household)
        {
            return FsError.Fail<FsExecResult>(ToolError.Codes.PermissionDenied,
                "This call carries no token the agent signed for a person, so nobody's reads or asks could be shown in a check.");
        }

        var tree = store.Repository(app).WorkTree;
        var manifestPath = Path.Combine(tree, AppManifest.FileName);
        if (!File.Exists(manifestPath)
            || AppManifest.Parse(await File.ReadAllTextAsync(manifestPath, ct)) is not AppManifestParse.Valid { Manifest: var manifest })
        {
            return Exec(cwd, "", $"nothing checked: {AppManifest.FileName} is missing or breaks its rules, so the preview serves nothing.", 1);
        }

        var assertions = await AssertionsAsync(tree, ct);
        if (only.Count > 0)
        {
            var named = assertions.Select(a => a.File[(AssertionsDirectory.Length + 1)..]).ToList();
            if (only.FirstOrDefault(name => !named.Contains(name, StringComparer.Ordinal)) is { } missing)
            {
                return Exec(cwd, "", $"{missing} is not in {AssertionsDirectory}/: {(named.Count == 0 ? "it has none" : string.Join(", ", named))}.", 2);
            }

            assertions = [.. assertions.Where(a => only.Contains(a.File[(AssertionsDirectory.Length + 1)..]))];
        }
        else if (asked.Refuse.Count > 0)
        {
            // The suite asserts what a household's answers show: refused them, it would fail whole.
            assertions = [];
        }

        var (settings, problem) = await checks.SettingsAsync(app, SettingsFile, ct);
        if (problem is not null)
        {
            return Exec(cwd, "", $"nothing checked: {SettingsFile} is nothing a page could have saved. {problem.Message}", 1);
        }

        var request = new CheckRequest(viewports, route, manifest, assertions, callToken, household, settings, parallel)
        {
            Refuse = asked.Refuse
        };
        var ranOf = asked.Refuse.Count == 0
            ? ""
            : $"refused every {Listed(asked.Refuse)} (transient_dependency, as a household that does not answer): "
              + "a page that copes says so and throws nothing\n";
        if (asked.Failed)
        {
            if (assertions.Count == 0)
            {
                return Exec(cwd, "", $"--failed runs files of {AssertionsDirectory}/, and there are none.", 2);
            }

            var left = await checks.NotPassedAsync(app, request, ct);
            if (left.Count == 0)
            {
                var files = assertions.Count == 1 ? "the one file" : $"each of the {assertions.Count} files";
                return Exec(cwd,
                    $"nothing ran: {files} in {AssertionsDirectory}/ has passed as it is now, at {route} on {string.Join(", ", viewports.Select(v => v.Name))}; "
                    + $"{AppsFileSystem.ChecksOutput}/{AppChecks.LatestDirectory}/ is the last check's still\n" + await MetAsync(app, "the served version", ct),
                    "", 0);
            }

            ranOf = $"ran the {left.Count} of {assertions.Count} files in {AssertionsDirectory}/ that had not passed as they are now\n";
            request = request with { Assertions = left };
        }

        var outcome = await checks.RunAsync(app, request, ct);
        return outcome switch
        {
            CheckOutcome.Refused { Limit: var limit, Value: var value } => AppsFileSystem.Quota<FsExecResult>(limit, value,
                "Other checks ran for the whole of this one's deadline, waiting for a slot; check again once they have finished."),
            CheckOutcome.Ran { Report: var report } => Exec(cwd,
                ranOf + CheckSummary(app, report, request.Assertions.Count) + LeftUncaught(report) + await MetAsync(app, "the served version", ct),
                report.Error ?? "", report.DeadlineHit || report.Error is not null || report.Viewports.Any(v => v.Assertions.Any(a => !a.Passed))
                || report.Background is { Passed: false } || LeftUncaught(report).Length > 0
                    ? 1
                    : 0),
            _ => throw new InvalidOperationException("A check runs or is refused.")
        };
    }

    // What a check that refused its page's calls is for: an error or a rejection the page left unhandled is
    // what a person would have met, so it fails the check, which a household that answers never does for it.
    private static string LeftUncaught(CheckReport report) =>
        report.Refused is null
        || report.Viewports.Select(v => (v.Name, Left: v.Console.Count(c => c.Type == ConsoleEntry.Uncaught))).Where(v => v.Left > 0).ToList()
            is not { Count: > 0 } left
            ? ""
            : $"the page left {Listed([.. left.Select(v => $"{Count(v.Left, "error")} uncaught at {v.Name}")])}: "
              + "catch what a refused call throws and say it in the page\n";

    private static string Listed(IReadOnlyList<string> words) =>
        words.Count < 2 ? string.Concat(words) : $"{string.Join(", ", words.Take(words.Count - 1))} and {words[^1]}";

    private sealed record CheckAsked(
        IReadOnlyList<CheckViewport> Viewports, string Path, IReadOnlyList<string> Only, int? Parallel, bool Failed,
        IReadOnlyList<string> Refuse);

    // `--viewport WxH` (repeatable), `--path /route`, `--only <file>` (repeatable: a file of checks/,
    // with or without the directory), `--failed` (alone of them a word with no value, and never beside
    // `--only`: each says which files), `--parallel N` and `--refuse <kind>` (repeatable, and never beside
    // `--failed`: what passes refused is no pass), or null for anything else.
    private static CheckAsked? CheckArguments(IReadOnlyList<string> args, int maxParallel)
    {
        int? parallel = null;
        var viewports = new List<CheckViewport>();
        var only = new List<string>();
        var refuse = new List<string>();
        var route = "/";
        var failed = false;
        var i = 0;
        while (i < args.Count)
        {
            if (args[i] == "--failed")
            {
                failed = true;
                i++;
                continue;
            }

            if (i + 1 >= args.Count)
            {
                return null;
            }

            switch (args[i], args[i + 1])
            {
                case ("--viewport", var size) when size.Split('x') is [var w, var h]
                                                  && int.TryParse(w, out var width) && int.TryParse(h, out var height)
                                                  && width is >= MinViewportSide and <= MaxViewportSide
                                                  && height is >= MinViewportSide and <= MaxViewportSide:
                    viewports.Add(new CheckViewport(width, height));
                    break;
                case ("--path", var asked) when asked.StartsWith('/') && asked.Length <= 512 && !asked.Any(char.IsWhiteSpace):
                    route = asked;
                    break;
                case ("--only", var file) when AssertionName(file) is { } name:
                    only.Add(name);
                    break;
                case ("--parallel", var many) when int.TryParse(many, out var atOnce) && atOnce >= 1 && atOnce <= maxParallel:
                    parallel = atOnce;
                    break;
                case (CheckRefusals.Flag, var kind) when CheckRefusals.Kinds.Contains(kind, StringComparer.Ordinal):
                    refuse.Add(kind);
                    break;
                default:
                    return null;
            }

            i += 2;
        }

        return viewports.Count > MaxViewports || (failed && (only.Count > 0 || refuse.Count > 0))
            ? null
            : new CheckAsked(
                viewports.Count == 0 ? AppChecks.DefaultViewports : viewports.Distinct().ToList(), route, only.Distinct().ToList(), parallel, failed,
                refuse.Distinct().ToList());
    }

    // An assertion file's name in checks/, however the agent spelled it: `relato.js`, `checks/relato.js`,
    // `./checks/relato.js` or `relato`. Null for a path anywhere else.
    private static string? AssertionName(string file)
    {
        var name = file.StartsWith("./", StringComparison.Ordinal) ? file[2..] : file;
        name = name.StartsWith($"{AssertionsDirectory}/", StringComparison.Ordinal) ? name[(AssertionsDirectory.Length + 1)..] : name;
        name = name.EndsWith(".js", StringComparison.Ordinal) ? name : $"{name}.js";
        return name.Length > 3 && !name.Contains('/') && !name.Contains('\\') && name != ".js" ? name : null;
    }

    // Counts per viewport, then what went wrong, so a fix needs no read of the report: a viewport that saw
    // exactly what one before it saw names that one instead of saying it all again.
    private static string CheckSummary(BuiltApp app, CheckReport report, int assertions)
    {
        var detailed = new List<(string Viewport, IReadOnlyList<string> Lines)>();
        var lines = report.Viewports.SelectMany(v =>
        {
            var counts = $"- {v.Name}: {v.Console.Count(c => c.Type is "error" or ConsoleEntry.Uncaught)} console errors, {v.FailedRequests.Count} failed requests, "
                         + $"{v.PolicyViolations.Count} policy violations, {v.RefusedReads.Count} refused reads, "
                         + $"{v.FailedAsks.Count} failed asks, {v.Writes.Count(w => w.ErrorCode is null)} mocked and "
                         + $"{v.Writes.Count(w => w.ErrorCode is not null)} refused writes, "
                         + $"{v.AskWrites.Sum(a => a.Writes.Count)} mocked by asks, "
                         + $"{v.Notifications.Count(n => n.ErrorCode is null)} mocked and "
                         + $"{v.Notifications.Count(n => n.ErrorCode is not null)} refused notifications, assertions "
                         + $"{v.Assertions.Count(a => a.Passed)} passed and {v.Assertions.Count(a => !a.Passed)} failed"
                         + (v.Settled ? "" : " (the page never went quiet)")
                         + (v.Finished || !report.DeadlineHit ? "" : $" (cut short at the deadline: {Unrun(v, assertions)})");
            var details = CheckDetails(v, new Uri(report.Origin).Host);
            var same = details.Count == 0 ? null : detailed.FirstOrDefault(d => d.Lines.SequenceEqual(details)).Viewport;
            detailed.Add((v.Name, details));
            IEnumerable<string> seen = same is not null ? [$"  the same as {same}"] : details;
            return seen.Prepend(counts).Concat(Slowest(v, report.Parallel));
        }).ToList();
        var waited = report.StartedAt - report.AskedAt;
        var waitedFor = waited >= TimeSpan.FromSeconds(1) ? $"waited {waited.TotalSeconds:0} s for another check to finish; " : "";
        var stopped = report.DeadlineHit ? $"stopped at its deadline of {Spoken(report.Deadline)}; " : "";
        // From the ask, as the deadline counts: how near the check came to it.
        var took = report.DeadlineHit ? "" : $" in {Spoken(report.FinishedAt - report.AskedAt)} of its {Spoken(report.Deadline)}";
        lines.AddRange(report.Background is { } script ? ScriptSummary(script) : []);
        var cut = report.DeadlineHit ? lines.Concat(Cut(report)).ToList() : lines;
        return $"checked the preview of {app.Slug} at {report.Path}{took}: {waitedFor}{stopped}\n{string.Join("\n", cut)}\n"
               + $"screenshots{(report.Parallel is null ? " (each viewport's -after.png once its assertions ran)" : "")}, the home-screen icon as it installs ({string.Join(", ", AppChecks.IconSizes.Select(AppChecks.IconFile))}) and "
               + $"{AppChecks.ReportFile} are in /{app.Slug}/{AppsFileSystem.ChecksOutput}/{AppChecks.LatestDirectory}/ (file_read shows a picture)\n";
    }

    // Each of the background script's runs as a viewport is: how it went, then what went wrong.
    private static IEnumerable<string> ScriptSummary(CheckScript script)
    {
        if (script.Error is { } why)
        {
            yield return $"- {script.Script} was not run: {why}";
        }

        if (script.Waited is { } waited && waited >= TimeSpan.FromSeconds(1))
        {
            yield return $"- {script.Script} waited {waited.TotalSeconds:0} s for the apps runner, which runs one script at a time";
        }

        foreach (var line in script.Runs.SelectMany((run, i) => Summarised(script, run, i + 1)))
        {
            yield return line;
        }
    }

    private static IEnumerable<string> Summarised(CheckScript script, CheckScriptRun run, int number)
    {
        var afresh = number > 1 && run.From == CheckScriptRun.Empty ? ", since run 1 did not end as it should" : "";
        IEnumerable<string> threw = run.Error is { } error
            ? [$"threw: {error.Name}: {error.Message.Split('\n')[0]}{(error.At is { } at ? $" ({at})" : "")}"]
            : [];
        IEnumerable<string> outOfTime = run.WaitingOn is { } waitingOn
            ? [$"failed: it ran out of the {CheckScriptRun.Seconds(script.Limit!.Value)} a run has, waiting on {(waitingOn.Count == 0 ? "no call" : string.Join(", ", waitingOn))}"]
            : [];
        IEnumerable<string> close = run.Warning is { } warning ? [$"warning: {warning}"] : [];
        var took = run.Took is { } time ? $" in {CheckScriptRun.Seconds(time)} of its {CheckScriptRun.Seconds(script.Limit!.Value)}" : "";
        return Detailed(outOfTime.Concat(close).Concat(threw)
                .Concat(run.RefusedCalls.Select(call => $"refused call: {call.Call}: {call.ErrorCode}: {call.Message}"))
                .Concat(run.Notifications.Select(Told)))
            .Prepend($"- {script.Script}, run {number} (from {run.From}{afresh}): {run.Ended}{took}, {Count(run.Console.Count, "console line")}, "
                     + $"{Count(run.RefusedCalls.Count, "refused call")}, {Count(run.Notifications.Count, "mocked notification")}");
    }

    private static string Count(int count, string what) => $"{count} {what}{(count == 1 ? "" : "s")}";

    private static string Told(AppNotificationEntry notification) => "mocked notification: "
        + (notification.Title is not { } title ? notification.Operation
            : notification.Body is { Length: > 0 } body ? $"{title}: {body}"
            : title);

    // What the deadline left undone, and how to fit a check inside it.
    private static IEnumerable<string> Cut(CheckReport report)
    {
        if (report.Unopened.Count > 0)
        {
            yield return $"- never opened: {string.Join(", ", report.Unopened)}";
        }

        if (!report.IconShown)
        {
            yield return "- the home-screen icon was not drawn";
        }

        yield return "  to fit: run what is left with --failed, check one --viewport at a time, several files at once with --parallel, or make the slowest assertions quicker";
    }

    private static string Unrun(ViewportReport viewport, int assertions) =>
        viewport.Screenshot is null ? "before its screenshot"
            : $"{viewport.Assertions.Count} of {assertions} assertions ran"
              + string.Concat(viewport.Running.Select(cut => $", {cut.File} still running after {CheckScriptRun.Seconds(cut.Took)}"));

    private const int SlowestNamed = 5;
    private static readonly TimeSpan _longAssertions = TimeSpan.FromSeconds(30);

    // Which assertions to make quicker, where a viewport's took long together. Run at once (`--parallel`) their
    // times add up past what the check took, which is said as such, not read as a check past its deadline.
    private static IEnumerable<string> Slowest(ViewportReport viewport, int? parallel)
    {
        var took = viewport.Assertions.Aggregate(TimeSpan.Zero, (sum, a) => sum + a.Took);
        if (took >= _longAssertions)
        {
            var slowest = viewport.Assertions.OrderByDescending(a => a.Took).Take(SlowestNamed);
            var together = parallel is { } pages ? $" together, up to {pages} at a time" : "";
            yield return $"  assertions took {took.TotalSeconds:0} s{together}, the slowest: "
                         + string.Join(", ", slowest.Select(a => $"{a.File} {CheckScriptRun.Seconds(a.Took)}"));
        }
    }

    private static string Spoken(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) || span.Seconds != 0 ? $"{span.TotalSeconds:0} s" : $"{span.TotalMinutes:0} min";

    private const int MaxDetailLines = 12;
    private const int MaxDetailLength = 240;

    private static IReadOnlyList<string> CheckDetails(ViewportReport v, string preview)
    {
        var all = v.Assertions.Where(a => !a.Passed).Select(a => $"failed: {a.File}: {a.Message}")
            .Concat(v.Console.Where(c => c.Type is "error" or ConsoleEntry.Uncaught)
                .Select(c => c.Type == ConsoleEntry.Uncaught ? $"uncaught: {c.Text}" : $"console error{Where(c.Location, preview)}: {c.Text}"))
            .Concat(v.FailedRequests.Select(r => $"failed request: {r.Method} {r.Url}: {(r.Status is { } status ? status : r.Error)}"))
            .Concat(v.PolicyViolations.Select(p => $"policy violation: {p.Directive} {p.BlockedUri ?? p.SourceFile ?? "inline"}"))
            .Concat(v.RefusedReads.Select(r => $"refused read: {r.Operation} {r.Path}: {r.ErrorCode ?? "unknown"}"
                                               + (r.Message is { } why ? $": {why}" : "")))
            .Concat(v.FailedAsks.Select(a => $"failed ask: {a.ErrorCode}" + (a.Message is { } why ? $": {why}" : "")
                                             + (a.Failure is { } said ? $" (the agent said: {said})" : "")
                                             + (a.Reply is { } reply ? $" (its reply: {reply})" : "")))
            .Concat(v.Writes.Where(w => w.ErrorCode is not null).Select(w => $"refused write: {w.ErrorCode}: {w.Message}"))
            .Concat(v.Notifications.Where(n => n.ErrorCode is not null).Select(n => $"refused notification: {n.ErrorCode}: {n.Message}"))
            // Last, so the cap cuts what a press would have written before anything that went wrong.
            .Concat(v.Writes.Where(w => w.ErrorCode is null).Select(w => $"{(w.Mocked == true ? "mocked write" : "write")}: "
                                                                          + string.Join(' ', Written(w))))
            // An ask's in the same shape, saying which ask made it.
            .Concat(v.AskWrites.SelectMany(a => a.Writes.Select(w => $"mocked write: {string.Join(' ', Written(w))}"
                                                                      + (a.Text is { } asked ? $" (by the ask: {asked})" : " (by an ask)"))))
            .Concat(v.Notifications.Where(n => n.ErrorCode is null).Select(Told));
        return Detailed(all);
    }

    private static IReadOnlyList<string> Detailed(IEnumerable<string> details)
    {
        var all = details.Select(line => $"  {Clip(line)}").ToList();
        return all.Count <= MaxDetailLines
            ? all
            : [.. all.Take(MaxDetailLines), $"  and {all.Count - MaxDetailLines} more in {AppChecks.ReportFile}"];
    }

    // A write as the page asked it: the operation, its path (a move's both ends), a run's words as its line spells
    // them, and how a run ended where it ended badly (a mocked run of an action not there ends 127).
    private static IEnumerable<string> Written(AppWriteEntry write) =>
        new[] { write.Operation, write.Path, write.Destination }.OfType<string>()
            .Concat((write.Args ?? []).Select(BareAction.Quote))
            .Concat(write.ExitCode is { } code and not 0 ? [$"(exit {code})"] : []);

    // Where a console line came from, before its text so clipping keeps it: Chromium's line for a failed
    // load names the address only here. The preview's own addresses by path, a load's ":0:0" dropped.
    private static string Where(string? location, string preview)
    {
        if (string.IsNullOrEmpty(location))
        {
            return "";
        }

        var at = location.EndsWith(":0:0", StringComparison.Ordinal) ? location[..^4] : location;
        return Uri.TryCreate(at, UriKind.Absolute, out var uri) && string.Equals(uri.Host, preview, StringComparison.OrdinalIgnoreCase)
            ? $" at {uri.PathAndQuery}"
            : $" at {at}";
    }

    // One line of a detail: its first line only (an uncaught error's stack stays in the report), clipped.
    private static string Clip(string line)
    {
        var first = line.Split('\n')[0].TrimEnd();
        return first.Length <= MaxDetailLength ? first : $"{first[..MaxDetailLength]}…";
    }

    private async Task<FsResult<FsExecResult>> HistoryAsync(BuiltApp app, string cwd, IReadOnlyList<string> args, CancellationToken ct)
    {
        var limit = 20;
        if (args is not [] && !(args is ["--limit", var n] && int.TryParse(n, out limit) && limit is > 0 and <= 1000))
        {
            return Exec(cwd, "", $"usage: ./{History} [--limit N] — N from 1 to 1000.", 2);
        }

        var commits = await store.Repository(app).LogAsync(limit, ct);
        if (commits.Count == 0)
        {
            return Exec(cwd, $"no commits yet: ./{Publish} makes the first\n", "", 0);
        }

        var lines = commits.Select(c =>
            $"{(c.Sha == app.PublishedCommit ? "*" : " ")} {c.Short}  {c.At.UtcDateTime:yyyy-MM-dd HH:mm}Z  {c.Subject}"
            + (c.Sha == app.PublishedCommit ? "  (served)" : ""));
        return Exec(cwd, string.Join("\n", lines) + "\n", "", 0);
    }

    // A rollback is the way back to a version that worked, so it serves what was published whatever a
    // publish would now refuse, and says so of a model the agent no longer offers.
    private async Task<FsResult<FsExecResult>> RollbackAsync(
        BuiltApp app, string cwd, string revision, Caller caller, CancellationToken ct)
    {
        var (result, rolled) = await store.OneAtATimeAsync(app.HouseholdId, async () =>
        {
            if (await store.Repository(app).ResolveAsync(revision, ct) is not { } commit)
            {
                return (Exec(cwd, "", $"no commit '{revision}' in this app: ./{History} lists them.", 1), null);
            }

            var serving = store.Serving(app, commit.Sha);
            await store.SaveAsync(serving, ct);
            return (Exec(cwd,
                $"serving {commit.Short} ({commit.Subject}) at {BuiltAppId.Link(app.Slug, app.Id, appsDomain)}; "
                + $"history is unchanged, and ./{Publish} serves the working tree again\n", "", 0), (BuiltApp?)serving);
        }, ct);

        return rolled is not null && result is FsResult<FsExecResult>.Ok { Value: var answer }
            ? new FsResult<FsExecResult>.Ok(answer with { Stdout = answer.Stdout + await NoLongerOfferedAsync(rolled, caller, ct) })
            : result;
    }

    // Asked after the rollback, of a commit already served; a model that could not be checked is not said.
    private async Task<string> NoLongerOfferedAsync(BuiltApp rolled, Caller caller, CancellationToken ct) =>
        await store.PublishedManifestAsync(rolled, ct) is { } served
        && await models.OfAsync(rolled, served, caller.Household, ct) is AskModel.NotOffered { Problem: var problem }
            ? $"{problem}\n"
            : "";

    private static FsResult<FsExecResult> Exec(string cwd, string stdout, string stderr, int exitCode) =>
        new FsResult<FsExecResult>.Ok(new FsExecResult
        {
            Stdout = stdout, Stderr = stderr, ExitCode = exitCode, Truncated = false, TimedOut = false, DurationMs = 0, Cwd = cwd
        });
}