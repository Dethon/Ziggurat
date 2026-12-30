using System.Diagnostics;
using System.Text.RegularExpressions;
using Domain.Tools.Files;

namespace McpServerApps.Store;

// One built app's git repository, driven through the git CLI in the image. The git directory sits
// beside the working tree, never in it: everything in the tree is the agent's to write, and a git
// directory there would let a write to its hooks or config run code on this server. Every call
// neutralises what could reach git from outside: no system or global config, no hooks, no signing,
// no prompts, a fixed identity, and arguments passed as a list, never a shell line.
public sealed partial class AppRepository(string gitDirectory, string workTree)
{
    private const string Identity = "Ziggurat apps";
    private const string Email = "apps@ziggurat.invalid";
    private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);

    // Forced: a .gitignore in the tree (an npm project's names dist/) must not keep the build out of what is served. The
    // tree holds nothing the agent did not mean to publish but a file still on its way into it.
    private static readonly string[] _addAll = ["add", "--all", "--force", "--", ":/", $":(exclude,top,glob)**/{ArrivingFiles.Name}*"];

    // Where a restore keeps what the working tree held (RestoreAsync), one ref a commit: beside the branch, so that
    // holds what was published and nothing else.
    private const string KeptRefs = "refs/kept";

    private static readonly string[] _branchLocks = ["HEAD.lock", Path.Combine("refs", "heads", "main.lock")];

    public string GitDirectory => gitDirectory;
    public string WorkTree => workTree;

    // A file of the working tree by its path from the repository's root, segments already checked: its
    // first limit bytes, enough for the caller to tell one over its bound, or null for none there. No link
    // is followed on the way, a directory's included, since one would read whatever it points at.
    public async Task<byte[]?> TreeFileAsync(string path, int limit, CancellationToken ct)
    {
        var segments = path.Split('/');
        var walked = segments.Select((_, i) => Path.Combine([workTree, .. segments[..(i + 1)]])).ToList();
        if (walked.SkipLast(1).Any(directory => !Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null)
            || !File.Exists(walked[^1]) || new FileInfo(walked[^1]).LinkTarget is not null)
        {
            return null;
        }

        await using var file = File.OpenRead(walked[^1]);
        var buffer = new byte[Math.Min(limit, file.Length)];
        await file.ReadExactlyAsync(buffer, ct);
        return buffer;
    }

    public async Task InitAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(workTree);
        await GitAsync(ct, "init", "--quiet", "--template=", "--initial-branch=main");
        // A .gitattributes in the tree is the agent's file; this one, in the git directory, outranks
        // it, so what is committed and served is the bytes that were written.
        Directory.CreateDirectory(Path.Combine(gitDirectory, "info"));
        await File.WriteAllTextAsync(Path.Combine(gitDirectory, "info", "attributes"),
            "* -text -filter -ident -working-tree-encoding\n", ct);
    }

    // Commits whatever the working tree holds now, or answers null when it holds what the last
    // commit holds (there is then nothing new to serve). One at a time: the caller holds the app.
    public async Task<string?> CommitAllAsync(string message, CancellationToken ct)
    {
        // Nothing else commits here, so a lock on the branch was left by one killed as it committed.
        _branchLocks.Select(name => Path.Combine(gitDirectory, name)).ToList().ForEach(File.Delete);

        return await StagedAsync<string?>(async apart =>
        {
            var staged = await RunAsync(apart, ct, "diff", "--cached", "--quiet");
            if (staged.ExitCode == 0 && await HeadAsync(ct) is not null)
            {
                return null;
            }

            // To its end once begun: it holds the branch's own lock.
            await GitAsync(apart, CancellationToken.None, "commit", "--quiet", "--allow-empty", "--no-verify", "-m", message);
            return await HeadAsync(CancellationToken.None);
        }, ct);
    }

    // The working tree made what a commit holds, and the commit that holds what it held (KeptAsync). A file still on its
    // way into the tree stays, as does an empty directory, which no commit holds. One at a time: the caller holds the app.
    public Task<AppCommit> RestoreAsync(string commit, string keptAs, string madeFrom, CancellationToken ct) =>
        Sha().IsMatch(commit)
            ? StagedAsync(async apart =>
            {
                var held = await KeptAsync(await WrittenAsync(apart, ct), keptAs, madeFrom, ct);
                await TakeAsync(apart, commit);
                return held;
            }, ct)
            : throw new ArgumentException("Not a commit's hash.", nameof(commit));

    // The working tree made anew of a commit, where there is none.
    public async Task CheckOutAsync(string commit, CancellationToken ct)
    {
        Directory.CreateDirectory(workTree);
        await StagedAsync(async apart =>
        {
            await TakeAsync(apart, commit);
            return commit;
        }, ct);
    }

    // To its end once begun: stopped midway, the tree would be neither what it was nor what it is made.
    private Task TakeAsync(Dictionary<string, string> staged, string tree) =>
        GitAsync(staged, CancellationToken.None, "read-tree", "--reset", "-u", tree);

    // The commit that holds what the working tree does (KeptAsync), which is left as it is.
    public Task<AppCommit> KeepAsync(string keptAs, string madeFrom, CancellationToken ct) =>
        StagedAsync(async apart => await KeptAsync(await WrittenAsync(apart, ct), keptAs, madeFrom, ct), ct);

    private async Task<string> WrittenAsync(Dictionary<string, string> staged, CancellationToken ct) =>
        (await GitAsync(staged, ct, "write-tree")).Trim();

    // The commit that holds a tree: a published one, or one kept beside the branch since no publish judged it, there
    // already or named `keptAs` now. A kept one's parent is the commit its files were made from.
    private async Task<AppCommit> KeptAsync(string tree, string keptAs, string madeFrom, CancellationToken ct)
    {
        var published = await GitAsync(ct, "log", "HEAD", "--format=%T %H");
        var kept = await GitAsync(ct, "for-each-ref", "--format=%(tree) %(objectname) %(parent)", KeptRefs);
        var holding = $"{published}\n{kept}".Split('\n').Select(line => line.Split(' '))
            .FirstOrDefault(said => said[0] == tree && (said.Length < 3 || said[2] == madeFrom))?[1];
        if (holding is null)
        {
            holding = (await GitAsync(ct, "commit-tree", tree, "-p", madeFrom, "-m", keptAs)).Trim();
            await GitAsync(CancellationToken.None, "update-ref", $"{KeptRefs}/{holding}", holding);
        }

        return (await ResolveAsync(holding, CancellationToken.None))!;
    }

    // The working tree staged whole, for `work` to go on from by the environment it is handed: through an index of its
    // own, gone after. It starts empty, so every file is read for what it holds: kept, git would take one as unchanged
    // by its size and times to the second, and a rewrite of the same length in the same second (or after the clock
    // stepped back) was left out of a publish that then said nothing had changed. And the lock git holds on it, which
    // one killed midway never lets go of, is gone with it.
    private async Task<T> StagedAsync<T>(Func<Dictionary<string, string>, Task<T>> work, CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("app-commit-");
        var apart = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(scratch.FullName, "index") };
        try
        {
            await GitAsync(apart, ct, _addAll);
            return await work(apart);
        }
        catch (OperationCanceledException)
        {
            // What was added and never committed counts as the app's (BuiltAppStore.SizeOf).
            await RunAsync(CancellationToken.None, "prune", "--expire=now");
            throw;
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    public async Task<string?> HeadAsync(CancellationToken ct)
    {
        var head = await RunAsync(ct, "rev-parse", "--verify", "--quiet", "HEAD");
        return head.ExitCode == 0 ? head.Output.Trim() : null;
    }

    // Newest first, those a restore kept among them.
    public async Task<IReadOnlyList<AppCommit>> LogAsync(int limit, CancellationToken ct)
    {
        if (await HeadAsync(ct) is null)
        {
            return [];
        }

        var log = await GitAsync(ct, "log", "HEAD", $"--glob={KeptRefs}", "--date-order", $"--max-count={limit}", CommitFormat);
        return Commits(log, await KeptRefsAsync(ct));
    }

    private const string CommitFormat = "--format=%H%x09%h%x09%cI%x09%P%x09%s";

    private static IReadOnlyList<AppCommit> Commits(string listed, IReadOnlySet<string> kept) =>
    [
        .. listed.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 5))
            .Select(f => new AppCommit(f[0], f[1], DateTimeOffset.Parse(f[2]), f[4], kept.Contains(f[0]) ? f[3] : null))
    ];

    private async Task<IReadOnlySet<string>> KeptRefsAsync(CancellationToken ct) =>
        (await GitAsync(ct, "for-each-ref", "--format=%(objectname)", KeptRefs))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    // A revision the model wrote, as a commit of this repository, or null. Only a hash (or a prefix of
    // one) or HEAD with a ~N is read, so nothing the model writes is ever an option to git.
    public async Task<AppCommit?> ResolveAsync(string revision, CancellationToken ct)
    {
        if (!Revision().IsMatch(revision))
        {
            return null;
        }

        var resolved = await RunAsync(ct, "rev-parse", "--verify", "--quiet", "--end-of-options", $"{revision}^{{commit}}");
        if (resolved.ExitCode != 0)
        {
            return null;
        }

        var sha = resolved.Output.Trim();
        return Commits(await GitAsync(ct, "show", "--no-patch", CommitFormat, sha), await KeptRefsAsync(ct)).Single();
    }

    // What a commit holds at a path relative to the repository's root: a file's bytes as they were
    // committed, a directory, or nothing. One git process, its object named on stdin — never an argument —
    // so nothing in the path is ever read as an option; a path is segments the caller already checked.
    public async Task<CommittedEntry?> EntryAsync(string commit, string path, CancellationToken ct)
    {
        if (!Sha().IsMatch(commit) || path.Any(char.IsControl))
        {
            return null;
        }

        var output = await RunRawAsync($"{commit}:{path}\n", ct, "cat-file", "--batch");
        var newline = Array.IndexOf(output, (byte)'\n');
        var header = newline < 0 ? [] : System.Text.Encoding.UTF8.GetString(output, 0, newline).Split(' ');
        return header switch
        {
            [_, "blob", var size] when int.TryParse(size, out var length) && newline + 1 + length <= output.Length =>
                new CommittedEntry.File(output.AsSpan(newline + 1, length).ToArray()),
            [_, "tree", _] => new CommittedEntry.Directory(),
            _ => null
        };
    }

    // The working tree's files as CommitAllAsync would commit them now: by path, each by its mode and what it holds.
    // Through an index and an object store of its own, gone after: a check asks while a publish may be at the
    // repository's, and what git wrote there would count as the app's (BuiltAppStore.SizeOf).
    public async Task<IReadOnlyDictionary<string, string>> TreeFilesAsync(CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("app-tree-");
        try
        {
            var apart = Apart(scratch);
            await GitAsync(apart, ct, _addAll);
            return Files(await GitAsync(apart, ct, "ls-files", "--stage", "-z"), hash: 1);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    // An environment in which git reads this repository and writes nothing in it: its index and what it stores are in
    // `scratch`.
    private Dictionary<string, string> Apart(DirectoryInfo scratch) => new()
    {
        ["GIT_INDEX_FILE"] = Path.Combine(scratch.FullName, "index"),
        // There before git starts: without it git finds no repository.
        ["GIT_OBJECT_DIRECTORY"] = scratch.CreateSubdirectory("objects").FullName,
        ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = Path.Combine(gitDirectory, "objects"),
        ["GIT_CONFIG_COUNT"] = "1",
        ["GIT_CONFIG_KEY_0"] = "core.looseCompression",
        ["GIT_CONFIG_VALUE_0"] = "0"
    };

    // A commit's files, as TreeFilesAsync says a tree's.
    public async Task<IReadOnlyDictionary<string, string>> FilesOfAsync(string commit, CancellationToken ct) =>
        Sha().IsMatch(commit) ? await FilesInAsync([], commit, ct) : throw new ArgumentException("Not a commit's hash.", nameof(commit));

    private async Task<IReadOnlyDictionary<string, string>> FilesInAsync(Dictionary<string, string> environment, string tree, CancellationToken ct) =>
        Files(await GitAsync(environment, ct, "ls-tree", "-r", "-z", "--full-tree", tree), hash: 2);

    // What the working tree holds that a commit does not, file by file in the order of their paths; none where a
    // publish of the one would serve the other.
    public async Task<IReadOnlyList<AppFileDifference>> DifferencesAsync(string commit, CancellationToken ct) =>
        Differences(await FilesOfAsync(commit, ct), await TreeFilesAsync(ct));

    private static IReadOnlyList<AppFileDifference> Differences(IReadOnlyDictionary<string, string> committed, IReadOnlyDictionary<string, string> tree) =>
    [
        .. committed.Keys.Union(tree.Keys)
            .Where(path => committed.GetValueOrDefault(path) != tree.GetValueOrDefault(path))
            .Order(StringComparer.Ordinal)
            .Select(path => new AppFileDifference(path,
                !committed.ContainsKey(path) ? AppFileChange.Added : !tree.ContainsKey(path) ? AppFileChange.Missing : AppFileChange.Changed))
    ];

    // Git's own listing, `<mode> <…> <hash>` in its command's order, then a tab and the path: its --format would say
    // both commands alike, but quotes a path it finds unusual, -z or not.
    private static IReadOnlyDictionary<string, string> Files(string listed, int hash) =>
        listed.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 2))
            .ToDictionary(file => file[1], file => Held(file[0].Split(' '), hash), StringComparer.Ordinal);

    private static string Held(string[] said, int hash) => $"{said[0]} {said[hash]}";

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha();

    [GeneratedRegex("^([0-9a-fA-F]{4,40}|HEAD(~[0-9]{1,4})?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Revision();

    private Task<string> GitAsync(CancellationToken ct, params string[] args) => GitAsync([], ct, args);

    private async Task<string> GitAsync(Dictionary<string, string> environment, CancellationToken ct, params string[] args)
    {
        var result = await RunAsync(environment, ct, args);
        return result.ExitCode == 0
            ? result.Output
            : throw new InvalidOperationException($"git {args[0]} failed ({result.ExitCode}): {result.Error.Trim()}");
    }

    private Task<(int ExitCode, string Output, string Error)> RunAsync(CancellationToken ct, params string[] args) =>
        RunAsync([], ct, args);

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(
        Dictionary<string, string> environment, CancellationToken ct, params string[] args)
    {
        using var git = Start(args, environment);
        git.StandardInput.Close();
        return await FinishAsync(git, ct, async (stdout, token) => await stdout.ReadToEndAsync(token));
    }

    // Bytes, never text: a served file is an image as often as a page.
    private async Task<byte[]> RunRawAsync(string input, CancellationToken ct, params string[] args)
    {
        using var git = Start(args, []);
        await git.StandardInput.WriteAsync(input);
        git.StandardInput.Close();
        var (exitCode, output, error) = await FinishAsync(git, ct, async (stdout, token) =>
        {
            using var bytes = new MemoryStream();
            await stdout.BaseStream.CopyToAsync(bytes, token);
            return bytes.ToArray();
        });
        return exitCode == 0 ? output : throw new InvalidOperationException($"git {args[0]} failed ({exitCode}): {error.Trim()}");
    }

    private static async Task<(int ExitCode, T Output, string Error)> FinishAsync<T>(
        Process git, CancellationToken ct, Func<StreamReader, CancellationToken, Task<T>> read)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_deadline);
        var output = read(git.StandardOutput, deadline.Token);
        var error = git.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await git.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            git.Kill(entireProcessTree: true);
            throw;
        }

        return (git.ExitCode, await output, await error);
    }

    private Process Start(string[] args, Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UseShellExecute = false
        };
        foreach (var arg in (string[])
                 [
                     "-c", "core.hooksPath=/dev/null", "-c", "commit.gpgSign=false", "-c", "core.fsmonitor=false",
                     "-c", "core.autocrlf=false", "-c", "core.symlinks=false", "-c", $"user.name={Identity}",
                     "-c", $"user.email={Email}", "--git-dir", gitDirectory, "--work-tree", workTree, .. args
                 ])
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["HOME"] = gitDirectory;
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        return Process.Start(start) ?? throw new InvalidOperationException("git could not be started");
    }
}

// MadeFrom: of one kept of what working files held, the commit those were made from, and null of a published one.
public sealed record AppCommit(string Sha, string Short, DateTimeOffset At, string Subject, string? MadeFrom)
{
    // No publish judged it, so nothing serves it.
    public bool Kept => MadeFrom is not null;
}

// What the working tree did to a commit's file: wrote it otherwise, has it beside the commit's, or lacks it.
public enum AppFileChange
{
    Changed,
    Added,
    Missing
}

public sealed record AppFileDifference(string Path, AppFileChange Change);

public abstract record CommittedEntry
{
    public sealed record File(byte[] Bytes) : CommittedEntry;

    public sealed record Directory : CommittedEntry;
}