using System.Text;

namespace McpServerApps.Store;

// Another conversation's published work brought into working files made before it: git's own three-way merge, its two
// sides being what each did since the commit both came from.
public sealed partial class AppRepository
{
    // What stands in a file where both changed the same lines, in place of the hashes git would name the two by.
    public const string HereMark = "<<<<<<< this conversation";
    public const string TheirsMark = ">>>>>>> published";

    // `published` brought into a working tree made from `madeFrom`, and what it held kept as a commit (KeptAsync). Null
    // where nothing is left in it that the published commit does not hold, and it is then as it was. `built` are the
    // directories a build makes: two builds of two sources merge into neither's, so none is left in the tree. One at a
    // time: the caller holds the app.
    public Task<AppMerge?> MergeAsync(
        string madeFrom, string published, IReadOnlyList<string> built, string keptAs, CancellationToken ct) =>
        StagedAsync(async staged =>
        {
            var held = await WrittenAsync(staged, ct);
            // Its trees and commits are nobody's once the files are merged, and would count as the app's.
            var scratch = Directory.CreateTempSubdirectory("app-merge-");
            try
            {
                var apart = Apart(scratch);
                var start = await SideAsync(apart, madeFrom, built, null, ct);
                var here = await SideAsync(apart, held, built, start, ct);
                var theirs = await SideAsync(apart, published, built, start, ct);
                // A directory's rename would carry files another conversation added beside it elsewhere, unsaid.
                var merge = await RunAsync(apart, ct, "-c", "merge.directoryRenames=false",
                    "merge-tree", "--write-tree", "-z", "--name-only", "--no-messages", here.Commit, theirs.Commit);
                if (merge is not { ExitCode: 0 or 1 } || merge.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries) is not [var merged, .. var both])
                {
                    throw new InvalidOperationException($"git merge-tree failed ({merge.ExitCode}): {merge.Error.Trim()}");
                }

                if (merged == theirs.Tree)
                {
                    return null;
                }

                var before = await KeptAsync(held, keptAs, madeFrom, ct);
                await TakeAsync(new Dictionary<string, string>(apart) { ["GIT_INDEX_FILE"] = staged["GIT_INDEX_FILE"] }, merged);
                var ours = await FilesInAsync(apart, here.Tree, CancellationToken.None);
                var others = await FilesInAsync(apart, theirs.Tree, CancellationToken.None);
                var conflicts = both.Distinct(StringComparer.Ordinal)
                    .Select(path => new AppConflict(path,
                        MarkedHere(path, here.Commit, theirs.Commit) ? AppConflictKind.Marked
                        : ours.ContainsKey(path) == others.ContainsKey(path) ? AppConflictKind.BothChanged
                        : ours.ContainsKey(path) ? AppConflictKind.RemovedThere
                        : AppConflictKind.RemovedHere))
                    .ToList();
                return new AppMerge(before, Differences(ours, await FilesInAsync(apart, merged, CancellationToken.None)), conflicts);
            }
            finally
            {
                scratch.Delete(recursive: true);
            }
        }, ct);

    // Whether a file still holds a mark of a merge's: a file that is gone holds none.
    public async Task<bool> HoldsMarksAsync(string path, CancellationToken ct) =>
        await TreeFileAsync(path, int.MaxValue, ct) is { } bytes
        && Encoding.Latin1.GetString(bytes).Split('\n').Any(line =>
            line.StartsWith(HereMark, StringComparison.Ordinal) || line.StartsWith(TheirsMark, StringComparison.Ordinal));

    // One side of a merge, of a commit or a tree, without what is built in it. A commit rather than its tree alone: git
    // takes the start of a merge from what both sides' commits come from.
    private async Task<(string Tree, string Commit)> SideAsync(
        Dictionary<string, string> apart, string of, IReadOnlyList<string> built, (string Tree, string Commit)? start, CancellationToken ct)
    {
        await GitAsync(apart, ct, "read-tree", of);
        if (built.Count > 0)
        {
            await GitAsync(apart, ct, ["rm", "-r", "--cached", "--force", "--quiet", "--ignore-unmatch", "--", .. built.Select(root => $":(top,literal){root}")]);
        }

        var tree = await WrittenAsync(apart, ct);
        return (tree, (await GitAsync(apart, ct, ["commit-tree", tree, .. start is { } from ? ["-p", from.Commit] : (string[])[], "-m", "side"])).Trim());
    }

    // Git's marks in a file of the working tree worded for who reads them, or false for a file it left none in: one that
    // is no text, or that one side removed. Byte for byte otherwise, whatever the file's encoding.
    private bool MarkedHere(string path, string here, string theirs)
    {
        var file = Path.Combine(workTree, path);
        if (!File.Exists(file) || Encoding.Latin1.GetString(File.ReadAllBytes(file)) is not { } text
            || !text.Contains($"<<<<<<< {here}", StringComparison.Ordinal))
        {
            return false;
        }

        File.WriteAllBytes(file, Encoding.Latin1.GetBytes(text
            .Replace($"<<<<<<< {here}", HereMark, StringComparison.Ordinal)
            .Replace($">>>>>>> {theirs}", TheirsMark, StringComparison.Ordinal)));
        return true;
    }
}

// What the working files held before, what came into them, by path as DifferencesAsync says it, and where both had
// changed the same.
public sealed record AppMerge(AppCommit Before, IReadOnlyList<AppFileDifference> CameIn, IReadOnlyList<AppConflict> Conflicts);

public sealed record AppConflict(string Path, AppConflictKind Kind);

public enum AppConflictKind
{
    // The same lines of a text: both stand in the file, marked.
    Marked,

    // A file no mark can be left in: this conversation's stands.
    BothChanged,

    // Changed here and removed there: it stands.
    RemovedThere,

    // Removed here and changed there: it is back.
    RemovedHere
}