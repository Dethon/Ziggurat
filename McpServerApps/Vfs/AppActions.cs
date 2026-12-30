using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Asks;
using McpServerApps.Checks;
using McpServerApps.Publishing;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

// An app's action files, the closed catalog the apps mount runs in an app's directory (as /timers' and
// /schedules' are): ./publish, ./history, ./rollback, ./diff, ./update, ./restore and ./check, each answered as a command's
// exit and output, never a shell. The mount resolves the app and the action; what each does is here.
public sealed partial class AppActions(
    BuiltAppStore store, WorkingCopies copies, AppChecks checks, AskModels models, AppErrorLog errors, string appsDomain, int maxScriptBytes)
{
    public const string Publish = "publish";
    public const string History = "history";
    public const string Rollback = "rollback";
    public const string Diff = "diff";
    public const string Update = "update";
    public const string Restore = "restore";
    public const string Check = "check";

    public static readonly IReadOnlyList<string> Actions = [Publish, History, Rollback, Diff, Update, Restore, Check];

    // The app's own assertions (`checks/*.js` in its working tree), each run inside the page.
    public const string AssertionsDirectory = "checks";

    // What a check's page and script start with of a viewer's settings, where the app says.
    public const string SettingsFile = AssertionsDirectory + "/settings.json";

    // How many files a publish names of each thing it says of the checks.
    private const int MaxNamedFiles = 5;

    // How many differing files are listed, one a line; a tree of thousands may differ whole.
    private const int MaxListedFiles = 50;

    public static string Describe =>
        $"Run an app's action in its directory: ./{Publish} commits this conversation's working files and serves them, answering "
        + "the app's link (refused while a served page loads outside code without an exact version and integrity hash, or another conversation "
        + $"published since these files were made: ./{Update} brings what it published into them); "
        + $"./{History} [--limit N] lists its commits, the served one marked, and what other conversations have not published; ./{Rollback} <rev> "
        + $"serves an earlier commit without rewriting history, unpublished work left as it is; ./{Diff} [rev] lists the working files that "
        + $"differ from the served commit, or from <rev>; ./{Restore} [rev] puts them back to it, what they held kept as a commit ./{History} "
        + $"marks, and changes nothing served; ./{Check} [--viewport WxH]... [--path /route] [--only <file>.js]... [--parallel N] opens "
        + "the preview in a headless browser as the person (a phone and a desktop unless named), runs each "
        + $"{AssertionsDirectory}/*.js in the page (an async function body: returning passes, throwing fails; with --parallel, N at once, each in "
        + "a fresh page of its own; with --failed in place of --only, those alone that have not passed as they are now; with "
        + $"{CheckRefusals.Flag} {string.Join('|', CheckRefusals.Kinds)}, every such call answered as a household that does not answer, and only --only's files) and "
        + $"writes one PNG per viewport (another, -after, once its assertions ran) and report.json (console, failed requests, policy violations, an "
        + $"accessibility snapshot, assertions) to {AppsFileSystem.ChecksOutput}/latest/. Not a shell — anything else returns exit 127.";

    // Who runs an action, as the mount's call carries it: the conversation whose working files it is run on (the turn's
    // workspace), the turn's agent (named in a publish's commit), the call's household (asked what of a publish waits
    // on an owner) and the call's own token (what a check reads as).
    public sealed record Caller(ConversationRef Workspace, string? AgentId, ICallHousehold? Household, string? CallToken);

    // `action` as the command named it, without its `./`; `cwd` the directory exec ran in, answered back.
    public async Task<FsResult<FsExecResult>> RunAsync(
        BuiltApp app, string cwd, string action, IReadOnlyList<string> args, Caller caller, CancellationToken ct) =>
        action switch
        {
            Publish when args.Count == 0 => await PublishAsync(app, cwd, caller, ct),
            Publish => Exec(cwd, "", $"{Publish} takes no arguments: it commits the whole working tree and serves it.", 2),
            History => await HistoryAsync(app, cwd, args, caller, ct),
            Rollback when args is [var revision] => await RollbackAsync(app, cwd, revision, caller, ct),
            Rollback => Exec(cwd, "", $"usage: ./{Rollback} <rev> — a commit from ./{History}.", 2),
            Diff when args.Count <= 1 => await DiffAsync(app, cwd, args.FirstOrDefault(), caller, ct),
            Update when args.Count == 0 => await UpdateAsync(app, cwd, caller, ct),
            Update => Exec(cwd, "", $"{Update} takes no arguments: it brings what is served now into the working files.", 2),
            Restore when args.Count <= 1 => await RestoreAsync(app, cwd, args.FirstOrDefault(), caller, ct),
            Diff => Exec(cwd, "", $"usage: ./{Diff} [rev] — a commit from ./{History}, the served one unless named.", 2),
            Restore => Exec(cwd, "", $"usage: ./{Restore} [rev] — a commit, or another conversation, from ./{History}; the served commit unless named.", 2),
            Check => await CheckAsync(app, cwd, args, caller, ct),
            _ => Exec(cwd, "", BareAction.NotFound(action, Actions), BareAction.NotFoundExit)
        };

    // The answer to a line that runs no action, as the reader of the line words it.
    public static FsResult<FsExecResult> Unread(string cwd, string problem) => Exec(cwd, "", problem, 2);

    // The publish itself runs one at a time per household; what of it waits on an owner is asked after, of
    // the household's spaces, so no other publish waits on the accounts service.
    private async Task<FsResult<FsExecResult>> PublishAsync(BuiltApp asked, string cwd, Caller caller, CancellationToken ct)
    {
        // Judged before the household's turn, as what waits on an owner is asked after it: the model may
        // need the accounts service's word. The turn publishes only the model that was judged.
        var judged = await JudgedModelAsync(asked, caller, ct);
        var (result, served) = await store.OneAtATimeAsync(asked, async now =>
        {
            using var held = await copies.HoldAsync(now, caller.Workspace, ct);
            var (app, files) = (held.App, held.Files);
            if (files.Copy is null && app.PublishedCommit is { } unchanged)
            {
                return (await NothingChangedAsync(app, cwd, unchanged, ct), await store.PublishedManifestAsync(app, ct));
            }

            var repository = files.Repository;
            if (files.Copy is { } own && app.PublishedCommit is { } since && own.Base != since)
            {
                if (await HoldsNothingOfItsOwnAsync(repository, own, since, ct))
                {
                    copies.End(held);
                    return (await NothingChangedAsync(app, cwd, since, ct), await store.PublishedManifestAsync(app, ct));
                }

                return (Exec(cwd, "", $"nothing published: {await BehindAsync(app, own, ct)}, and serving them would take away what it holds. "
                    + $"./{Update} brings that in; then ./{Check} and ./{Publish}.", 1), null);
            }

            if (await MarkedAsync(repository, files.Copy?.Marked ?? [], ct) is { Count: > 0 } marked)
            {
                return (Exec(cwd, "", $"nothing published: {CheckWords.Listed(marked)} still {(marked.Count == 1 ? "has" : "have")} the marks "
                    + $"./{Update} left where both changed the same lines ({AppRepository.HereMark} … {AppRepository.TheirsMark}): "
                    + "make them say what they should, then publish again.", 1), null);
            }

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
            // What passed is what the served policy loads, recorded with the commit so serving parses nothing. To its end
            // once begun: the files are the commit's now, and are nobody's work any more.
            var serving = store.Serving(app, head) with
            {
                Pinned = new Dictionary<string, PinnedCode>(app.Pinned) { [head] = pinning.Pinned }
            };
            await store.SaveAsync(serving, CancellationToken.None);
            if (files.Copy is not null)
            {
                await checks.HandOverAsync(files, store.Shared(app), CancellationToken.None);
            }

            var published = await copies.PublishedAsync(held, serving);
            return (Exec(cwd, (committed is null
                ? NothingChanged(published, commit!)
                : $"published {commit!.Short}; the app is served at {LinkOf(published)}\n") + met + await StandingAsync(published, head, ct), "", 0),
                (AppManifest?)manifest);
        }, () => (FsError.NotFound<FsExecResult>(cwd), null), ct);

        return served is not null && result is FsResult<FsExecResult>.Ok { Value: var answer }
            ? new FsResult<FsExecResult>.Ok(answer with { Stdout = answer.Stdout + await WaitingOnAnOwnerAsync(asked, served, caller.Household, ct) })
            : result;
    }

    private string LinkOf(BuiltApp app) => BuiltAppId.Link(app.Slug, app.Id, appsDomain);

    private string NothingChanged(BuiltApp app, AppCommit served) => $"nothing changed since {served.Short}; serving it at {LinkOf(app)}\n";

    // A publish of a conversation that changed nothing: whatever is served stays so.
    private async Task<FsResult<FsExecResult>> NothingChangedAsync(BuiltApp app, string cwd, string served, CancellationToken ct) =>
        Exec(cwd, NothingChanged(app, (await store.Repository(app).ResolveAsync(served, ct))!)
                  + await MetAsync(app, "the served version", ct) + await StandingAsync(app, served, ct), "", 0);

    // How the app's checks stand on the commit now served, said and never waited on: which an edit touches is not
    // known, so all are stale after one, and a person may want the app as it is. Nothing where it has none.
    private async Task<string> StandingAsync(BuiltApp app, string commit, CancellationToken ct)
    {
        var files = store.Shared(app);
        var assertions = await AssertionsAsync(files.Repository.WorkTree, ct);
        if (assertions.Count == 0)
        {
            return "";
        }

        var (settings, problem) = await checks.SettingsAsync(files, SettingsFile, ct);
        var standing = await checks.StandingAsync(
            files, assertions, problem is null ? settings : "", AppCode.Of(await files.Repository.FilesOfAsync(commit, ct)), ct);
        var all = assertions.Count;
        string of(IReadOnlyList<string> files) => files.Count < all ? $"{files.Count} of its {all} checks" : all == 1 ? "its one check" : $"its {all} checks";
        static string named(IReadOnlyList<string> files) =>
            CheckWords.Listed([.. files.Take(MaxNamedFiles), .. files.Count > MaxNamedFiles ? [$"{files.Count - MaxNamedFiles} more"] : (string[])[]]);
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
        return $"people met {(more ? "at least " : "")}{CheckWords.Count(met.Count, "runtime error")} on {version} ({string.Join(", ", kinds)}; "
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
        var files = await copies.SeenByAsync(app, caller.Workspace, ct);
        var manifestPath = Path.Combine(files.Repository.WorkTree, AppManifest.FileName);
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
        if (CheckArguments.Parse(args, checks.MaxParallel) is not { Viewports: var viewports, Path: var route, Only: var only, Parallel: var parallel } asked)
        {
            return Exec(cwd, "",
                $"usage: ./{Check} [--viewport WxH]... [--path /route] [--only <file>.js]... | --failed [--parallel N] "
                + $"[{CheckRefusals.Flag} {string.Join('|', CheckRefusals.Kinds)}]... — at most {CheckArguments.MaxViewports} viewports, each side "
                + $"{CheckArguments.MinViewportSide} to {CheckArguments.MaxViewportSide}; the route starts with /; --only names files in {AssertionsDirectory}/, and "
                + $"--failed runs in their place the files that have not passed as they are now; --parallel is 1 to {checks.MaxParallel}; "
                + $"{CheckRefusals.Flag} answers every call of that kind as a household that does not answer, runs only the files --only names, "
                + "and is never beside --failed.", 2);
        }

        if (caller.CallToken is not { } callToken || caller.Household is not { } household)
        {
            return FsError.Fail<FsExecResult>(ToolError.Codes.PermissionDenied,
                "This call carries no token the agent signed for a person, so nobody's reads or asks could be shown in a check.");
        }

        var files = await copies.SeenByAsync(app, caller.Workspace, ct);
        var tree = files.Repository.WorkTree;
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

        var (settings, problem) = await checks.SettingsAsync(files, SettingsFile, ct);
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
            : $"refused every {CheckWords.Listed(asked.Refuse)} (transient_dependency, as a household that does not answer): "
              + "a page that copes says so and throws nothing\n";
        if (asked.Failed)
        {
            if (assertions.Count == 0)
            {
                return Exec(cwd, "", $"--failed runs files of {AssertionsDirectory}/, and there are none.", 2);
            }

            var left = await checks.NotPassedAsync(files, request, ct);
            if (left.Count == 0)
            {
                var all = assertions.Count == 1 ? "the one file" : $"each of the {assertions.Count} files";
                return Exec(cwd,
                    $"nothing ran: {all} in {AssertionsDirectory}/ has passed as it is now, at {route} on {string.Join(", ", viewports.Select(v => v.Name))}; "
                    + $"{AppsFileSystem.ChecksOutput}/{AppChecks.LatestDirectory}/ is the last check's still\n" + await MetAsync(app, "the served version", ct),
                    "", 0);
            }

            ranOf = $"ran the {left.Count} of {assertions.Count} files in {AssertionsDirectory}/ that had not passed as they are now\n";
            request = request with { Assertions = left };
        }

        var outcome = await checks.RunAsync(app, files, request, ct);
        return outcome switch
        {
            CheckOutcome.Refused { Limit: var limit, Value: var value } => new FsResult<FsExecResult>.Err(AppsFileSystem.Quota(limit, value,
                "Other checks ran for the whole of this one's deadline, waiting for a slot; check again once they have finished.")),
            CheckOutcome.Gone => FsError.NotFound<FsExecResult>(cwd),
            CheckOutcome.Ran { Report: var report } => Exec(cwd,
                ranOf + CheckWords.Summary(app, report, request.Assertions.Count) + CheckWords.LeftUncaught(report) + await MetAsync(app, "the served version", ct),
                report.Error ?? "", report.Passed ? 0 : 1),
            _ => throw new InvalidOperationException("A check runs, is refused or finds no app.")
        };
    }

    private async Task<FsResult<FsExecResult>> HistoryAsync(BuiltApp app, string cwd, IReadOnlyList<string> args, Caller caller, CancellationToken ct)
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
            + (c.Sha == app.PublishedCommit ? "  (served)" : c.Kept ? $"  (kept, never published)" : ""));
        return Exec(cwd, string.Join("\n", lines) + "\n" + await UnpublishedElsewhereAsync(app, caller, ct)
            + await IfBehindAsync(app, await copies.SeenByAsync(app, caller.Workspace, ct), ct), "", 0);
    }

    // A rollback is the way back to a version that worked, so it serves what was published whatever a
    // publish would now refuse, and says so of a model the agent no longer offers.
    private async Task<FsResult<FsExecResult>> RollbackAsync(
        BuiltApp asked, string cwd, string revision, Caller caller, CancellationToken ct)
    {
        var (result, rolled) = await store.OneAtATimeAsync(asked, async now =>
        {
            using var held = await copies.HoldAsync(now, caller.Workspace, ct);
            var app = held.App;
            if (await store.Repository(app).ResolveAsync(revision, ct) is not { } commit)
            {
                return (NoSuchCommit(cwd, revision), null);
            }

            if (commit.Kept)
            {
                return (Exec(cwd, "", $"{commit.Short} was never published, so nothing checked that it can be served: "
                                      + $"./{Restore} {commit.Short} puts the working files to it, and ./{Publish} serves them.", 1), null);
            }

            var before = app.PublishedCommit;
            var serving = store.Serving(app, commit.Sha);
            await store.SaveAsync(serving, CancellationToken.None);
            serving = await copies.SettledAsync(serving, CancellationToken.None);
            var said = $"{(commit.Sha == before ? "already " : "")}serving {commit.Short} ({commit.Subject}) at {LinkOf(app)}; history is unchanged, ";
            if (held.Files.Copy is not { } own)
            {
                return (Exec(cwd, said + "and the working files are this commit's"
                    + (commit.Sha == before || await store.Repository(app).ResolveAsync(before!, ct) is not { } replaced
                        ? "\n"
                        : $": ./{Restore} {replaced.Short} goes on from the version this replaced\n"), "", 0), (BuiltApp?)serving);
            }

            // It is this conversation that chose what is served, so its files are not behind by it.
            if (own.Base == before)
            {
                await copies.SaveAsync(app, own with { Base = commit.Sha }, CancellationToken.None);
            }

            return (Exec(cwd, said + "and the working files are left as they are: "
                + $"./{Restore} puts them back to this commit, ./{Publish} serves them\n", "", 0), serving);
        }, () => (FsError.NotFound<FsExecResult>(cwd), null), ct);

        return rolled is not null && result is FsResult<FsExecResult>.Ok { Value: var answer }
            ? new FsResult<FsExecResult>.Ok(answer with { Stdout = answer.Stdout + await NoLongerOfferedAsync(rolled, caller, ct) })
            : result;
    }

    private static FsResult<FsExecResult> NoSuchCommit(string cwd, string revision) =>
        Exec(cwd, "", $"no commit '{revision}' in this app: ./{History} lists them.", 1);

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