using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using McpServerApps.Checks;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

// What is done with the calling conversation's working files beside publishing them: held against a commit, brought up to
// the one served now, put back to an earlier one.
public sealed partial class AppActions
{
    private async Task<FsResult<FsExecResult>> DiffAsync(BuiltApp app, string cwd, string? revision, Caller caller, CancellationToken ct)
    {
        var files = await copies.SeenByAsync(app, caller.Workspace, ct);
        var (commit, refusal) = await ComparedWithAsync(app, cwd, revision ?? files.Copy?.Base, ct);
        if (commit is null)
        {
            return refusal!;
        }

        var differences = await files.Repository.DifferencesAsync(commit.Sha, ct);
        return Exec(cwd, differences.Count == 0
            ? $"the working files match {Named(app, commit)}\n"
            : $"the working files differ from {Named(app, commit)} in {CheckWords.Count(differences.Count, "file")}:\n{Listed(differences)}", "", 0);
    }

    // The way back for the files themselves, as a rollback is for what is served. The manifest comes back with them:
    // whichever commit it is of, it was kept in the tree as any manifest is, whole and by a household's agent. Back at
    // the served version there is nothing of the conversation's own left to have.
    private Task<FsResult<FsExecResult>> RestoreAsync(BuiltApp asked, string cwd, string? revision, Caller caller, CancellationToken ct) =>
        store.OneAtATimeAsync(asked, async now =>
        {
            var (commit, refusal) = await ComparedWithAsync(now, cwd, revision, ct);
            if (commit is null)
            {
                return refusal!;
            }

            var toServed = commit.Sha == now.PublishedCommit;
            using var held = await (toServed ? copies.HoldAsync(now, caller.Workspace, ct) : copies.HoldToChangeAsync(now, caller.Workspace, ct));
            var (app, repository) = (held.App, held.Files.Repository);
            var differences = await repository.DifferencesAsync(commit.Sha, ct);
            if (differences.Count == 0 || held.Files.Copy is not { } own)
            {
                if (toServed || held.IsNew)
                {
                    copies.End(held);
                }

                return Exec(cwd, $"the working files match {Named(app, commit)} already: nothing changed\n", "", 0);
            }

            var keptAs = $"Working files before a restore to {commit.Short}, from a turn of {caller.AgentId ?? app.BuildingAgent}";
            AppCommit before;
            if (toServed)
            {
                before = await repository.KeepAsync(keptAs, own.Base, ct);
                copies.End(held);
            }
            else
            {
                before = await repository.RestoreAsync(commit.Sha, keptAs, own.Base, ct);
                await copies.SaveAsync(app, own with { Base = commit.MadeFrom ?? own.Base, Marked = [] }, CancellationToken.None);
            }

            return Exec(cwd,
                $"the working files are back to {Named(app, commit)}, and what is served is unchanged; "
                + $"{CheckWords.Count(differences.Count, "file")} differed:\n{Listed(differences)}"
                + Before(before), "", 0);
        }, () => FsError.NotFound<FsExecResult>(cwd), ct);

    // What was served since the working files were made from it, brought into them: another conversation's work, or what
    // a rollback went back to. What neither side can be chosen in is left for the agent to settle.
    private Task<FsResult<FsExecResult>> UpdateAsync(BuiltApp asked, string cwd, Caller caller, CancellationToken ct) =>
        store.OneAtATimeAsync(asked, async now =>
        {
            using var held = await copies.HoldAsync(now, caller.Workspace, ct);
            var app = held.App;
            if (app.PublishedCommit is not { } served)
            {
                return Exec(cwd, "nothing to update: until the first publish every conversation works on the same files\n", "", 0);
            }

            var repository = held.Files.Repository;
            var commit = (await repository.ResolveAsync(served, ct))!;
            if (held.Files.Copy is not { } own || own.Base == served)
            {
                return Exec(cwd, $"nothing to update: the working files are made from {Named(app, commit)}\n", "", 0);
            }

            var built = await BuiltAsync(repository, served, ct);
            var merge = await repository.MergeAsync(
                own.Base, served, built, $"Working files before an update to {commit.Short}, from a turn of {caller.AgentId ?? app.BuildingAgent}", ct);
            if (merge is null)
            {
                copies.End(held);
                return Exec(cwd, $"the working files held nothing {Named(app, commit)} does not: they are that version's now\n", "", 0);
            }

            await copies.SaveAsync(app, own with
            {
                Base = served,
                Marked = [.. own.Marked.Union(merge.Conflicts.Where(conflict => conflict.Kind == AppConflictKind.Marked).Select(conflict => conflict.Path))]
            }, CancellationToken.None);
            return Exec(cwd,
                $"the working files now have what {Named(app, commit)} holds beside their own changes; "
                + $"{CheckWords.Count(merge.CameIn.Count, "file")} changed here by it{(merge.CameIn.Count > 0 ? ":\n" : "\n")}{Listed(merge.CameIn)}"
                + (merge.Conflicts.Count > 0 ? $"in conflict, for you to settle:\n{string.Concat(merge.Conflicts.Select(Settling))}" : "")
                + string.Concat(built.Select(root => $"{root}/ is built, so it was not merged and is gone: build it again before a ./{Check} or a ./{Publish}\n"))
                + Before(merge.Before), "", 0);
        }, () => FsError.NotFound<FsExecResult>(cwd), ct);

    private static string Settling(AppConflict conflict) => conflict.Path + (conflict.Kind switch
    {
        AppConflictKind.Marked => $": both changed the same lines, and both stand in it, marked {AppRepository.HereMark} … {AppRepository.TheirsMark}: "
                                  + $"./{Publish} waits until no mark is left",
        AppConflictKind.BothChanged => ": both changed it, and it is as this conversation has it",
        AppConflictKind.RemovedThere => ": changed here, removed there, and it is still here",
        _ => ": removed here, changed there, and it is back as it is there"
    }) + "\n";

    // The directories a build makes of the working files, by what they and the served version say: the one a manifest
    // serves, where the package builds or git is told to ignore it.
    private static async Task<IReadOnlyList<string>> BuiltAsync(AppRepository repository, string served, CancellationToken ct)
    {
        const int most = 256 * 1024;
        async Task<string?> here(string path) => await repository.TreeFileAsync(path, most, ct) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;
        async Task<string?> there(string path) =>
            await repository.EntryAsync(served, path, ct) is CommittedEntry.File { Bytes: var bytes } ? Encoding.UTF8.GetString(bytes) : null;
        return [.. (await Task.WhenAll(BuiltRootAsync(here), BuiltRootAsync(there))).OfType<string>().Distinct(StringComparer.Ordinal)];
    }

    private static async Task<string?> BuiltRootAsync(Func<string, Task<string?>> read)
    {
        if (await read(AppManifest.FileName) is not { } json
            || AppManifest.ParsePublished(json) is not AppManifestParse.Valid { Manifest.Root: { Length: > 0 } root } || root == ".")
        {
            return null;
        }

        var isIgnored = (await read(".gitignore"))?.Split('\n').Select(line => line.Trim().Trim('/'))
            .Any(line => line == root || line == root[(root.LastIndexOf('/') + 1)..]) ?? false;
        return isIgnored || IsBuilt(await read("package.json")) ? root : null;
    }

    private static bool IsBuilt(string? package)
    {
        try
        {
            return package is not null && JsonNode.Parse(package) is JsonObject said && said["scripts"] is JsonObject scripts && scripts.ContainsKey("build");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Behind what is served, a copy whose changes came to nothing is no work to bring anything into.
    private static async Task<bool> HoldsNothingOfItsOwnAsync(AppRepository repository, WorkingCopy own, string served, CancellationToken ct)
    {
        var files = await repository.TreeFilesAsync(ct);
        return AreSame(files, await repository.FilesOfAsync(own.Base, ct)) || AreSame(files, await repository.FilesOfAsync(served, ct));
    }

    private static bool AreSame(IReadOnlyDictionary<string, string> files, IReadOnlyDictionary<string, string> others) =>
        files.Count == others.Count && files.All(file => others.GetValueOrDefault(file.Key) == file.Value);

    private async Task<string> BehindAsync(BuiltApp app, WorkingCopy own, CancellationToken ct)
    {
        var repository = store.Repository(app);
        return $"the working files were made from {(await repository.ResolveAsync(own.Base, ct))?.Short}, and "
               + $"{(await repository.ResolveAsync(app.PublishedCommit!, ct))?.Short} is served since";
    }

    // The files an update left marks in that still have one.
    private static async Task<IReadOnlyList<string>> MarkedAsync(WorkingFiles files, CancellationToken ct)
    {
        var marked = await Task.WhenAll((files.Copy?.Marked ?? [])
            .Select(async path => (Path: path, Is: await files.Repository.HoldsMarksAsync(path, ct))));
        return [.. marked.Where(file => file.Is).Select(file => file.Path)];
    }

    private static string Before(AppCommit before) =>
        $"what they held is {(before.Kept ? $"kept as {before.Short}, never published" : before.Short)}: ./{Restore} {before.Short} brings it back\n";

    // The commit the working files are held against: the one named, or the one served. One or the other of the two.
    private async Task<(AppCommit? Commit, FsResult<FsExecResult>? Refusal)> ComparedWithAsync(
        BuiltApp app, string cwd, string? revision, CancellationToken ct)
    {
        if ((revision ?? app.PublishedCommit) is not { } asked)
        {
            return (null, Exec(cwd, "", $"nothing is published yet, so there is no version to hold the working files against: ./{Publish} makes the first.", 1));
        }

        return await store.Repository(app).ResolveAsync(asked, ct) is { } commit ? (commit, null) : (null, NoSuchCommit(cwd, asked));
    }

    private static string Named(BuiltApp app, AppCommit commit) =>
        commit.Sha == app.PublishedCommit ? $"{commit.Short} (served)" : commit.Short;

    // Each on a line of its own: how the working file differs from the commit's, then its path.
    private static string Listed(IReadOnlyList<AppFileDifference> differences) =>
        string.Concat(differences.Take(MaxListedFiles).Select(file => $"{file.Change.ToString().ToLowerInvariant(),-8} {file.Path}\n"))
        + (differences.Count > MaxListedFiles ? $"and {differences.Count - MaxListedFiles} more\n" : "");
}