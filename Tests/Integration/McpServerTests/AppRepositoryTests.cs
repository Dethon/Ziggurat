using Domain.Tools.Files;
using McpServerApps.Store;
using Shouldly;

namespace Tests.Integration.McpServerTests;

public sealed class AppRepositoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("app-repository-");

    public void Dispose() => _root.Delete(recursive: true);

    // Git takes a file as unchanged by what stat says of it: its size, its times to the second, its inode. A
    // rewrite of the same length in the same second says the same, and only git's racy check catches it,
    // which reads the index's own time; WSL steps its clock back a second now and then, and a publish then
    // said nothing had changed (AppsPublishingTests' rollback case, in a full run). What stat cannot tell
    // apart is made so here: the same times, git told not to read ctime.
    [Fact]
    public async Task CommitAll_CommitsARewriteStatCannotTellFromWhatWasThere()
    {
        var repository = new AppRepository(Path.Combine(_root.FullName, "git"), Path.Combine(_root.FullName, "tree"));
        await repository.InitAsync(CancellationToken.None);
        await File.AppendAllTextAsync(Path.Combine(repository.GitDirectory, "config"), "[core]\n\ttrustctime = false\n");
        var page = Path.Combine(repository.WorkTree, "index.html");
        var written = DateTime.UtcNow.AddMinutes(-5);
        await File.WriteAllTextAsync(page, "<h1>One</h1>");
        File.SetLastWriteTimeUtc(page, written);
        var first = await repository.CommitAllAsync("one", CancellationToken.None);
        await File.WriteAllTextAsync(page, "<h1>Two</h1>");
        File.SetLastWriteTimeUtc(page, written);
        var second = await repository.CommitAllAsync("two", CancellationToken.None);

        second.ShouldNotBeNull("a rewrite is committed however stat reads it");
        second.ShouldNotBe(first);
        var served = await repository.EntryAsync(second, "index.html", CancellationToken.None);
        System.Text.Encoding.UTF8.GetString(served.ShouldBeOfType<CommittedEntry.File>().Bytes).ShouldBe("<h1>Two</h1>");
    }

    // What a check ran on and what a publish serves are compared by these two: one tree is one list, whichever
    // way it is read, for a file git would ignore, a name git would quote and an empty file alike. One still on its way
    // into the tree is in neither.
    [Fact]
    public async Task TheFilesOfTheWorkingTree_AreThoseOfItsCommit()
    {
        var repository = await RepositoryAsync(
            ("index.html", "<h1>One</h1>"), (".gitignore", "dist/\n"), ("dist/app.js", "1"), ("año nuevo \"1\".js", "2"), ("empty.js", ""),
            ($"{ArrivingFiles.Name}-1", "ha"), ($"dist/{ArrivingFiles.Name}-2", "ha"));

        var tree = await repository.TreeFilesAsync(CancellationToken.None);
        var commit = await repository.CommitAllAsync("one", CancellationToken.None);

        tree.Keys.Order(StringComparer.Ordinal).ShouldBe([".gitignore", "año nuevo \"1\".js", "dist/app.js", "empty.js", "index.html"], ignoreOrder: true);
        (await repository.FilesOfAsync(commit!, CancellationToken.None)).ShouldBe(tree, ignoreOrder: true);
        await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, "index.html"), "<h1>Two</h1>");
        (await repository.TreeFilesAsync(CancellationToken.None))["index.html"].ShouldNotBe(tree["index.html"]);
    }

    // A publish stopped as git works kills it where it stands: the lock it held refused every publish after it, for good,
    // and what it had half written counted as the app's.
    [Fact]
    public async Task APublishStoppedMidway_LeavesTheNextOneFree_AndNothingBehind()
    {
        var repository = await RepositoryAsync(("index.html", "<h1>One</h1>"));
        (await repository.CommitAllAsync("one", CancellationToken.None)).ShouldNotBeNull();
        await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, "index.html"), "<h1>Two</h1>");
        // What a killed git leaves, whenever it was killed.
        await File.WriteAllTextAsync(Path.Combine(repository.GitDirectory, "index.lock"), "");
        var half = Path.Combine(Directory.CreateDirectory(Path.Combine(repository.GitDirectory, "objects", "ab")).FullName, "tmp_obj_Killed");
        await File.WriteAllTextAsync(half, "half a picture");

        await Should.ThrowAsync<OperationCanceledException>(() => repository.CommitAllAsync("stopped", new CancellationToken(canceled: true)));
        var next = await repository.CommitAllAsync("two", CancellationToken.None);

        (await repository.EntryAsync(next.ShouldNotBeNull(), "index.html", CancellationToken.None)).ShouldBeOfType<CommittedEntry.File>();
        File.Exists(half).ShouldBeFalse();
    }

    // One killed as it committed, at its deadline or with the server, holds the branch's own lock too.
    [Theory]
    [InlineData("HEAD.lock")]
    [InlineData("refs/heads/main.lock")]
    public async Task ALockLeftByAPublishKilledAsItCommitted_DoesNotStopTheNext(string leftover)
    {
        var repository = await RepositoryAsync(("index.html", "<h1>One</h1>"));
        (await repository.CommitAllAsync("one", CancellationToken.None)).ShouldNotBeNull();
        await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, "index.html"), "<h1>Two</h1>");
        await File.WriteAllTextAsync(Path.Combine(repository.GitDirectory, leftover), "");

        (await repository.CommitAllAsync("two", CancellationToken.None)).ShouldNotBeNull();
    }

    // A check runs beside a publish, and spends nothing of the app's quota: nothing is written in its repository.
    [Fact]
    public async Task ReadingTheFilesOfTheWorkingTree_WritesNothingInTheRepository()
    {
        var repository = await RepositoryAsync(("index.html", "<h1>One</h1>"));
        await repository.CommitAllAsync("one", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, "index.html"), "<h1>Two</h1>");
        var before = Kept(repository);

        await repository.TreeFilesAsync(CancellationToken.None);

        Kept(repository).ShouldBe(before);
    }

    // The tree is the commit's again whatever stands in its place, a directory where it has a file included, and what
    // it held is the kept commit's, a rewrite stat cannot tell apart too. A file on its way in is some call's still.
    [Fact]
    public async Task ARestore_MakesTheTreeTheCommits_AndKeepsWhatItHeld()
    {
        var repository = await RepositoryAsync(("index.html", "<h1>One</h1>"), ("art", "a file"), ("src/deep/a.js", "1"), (".gitignore", "dist/\n"));
        var page = Path.Combine(repository.WorkTree, "index.html");
        var written = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(page, written);
        var published = (await repository.CommitAllAsync("one", CancellationToken.None)).ShouldNotBeNull();
        await File.WriteAllTextAsync(page, "<h1>Two</h1>");
        File.SetLastWriteTimeUtc(page, written);
        File.Delete(Path.Combine(repository.WorkTree, "art"));
        Directory.Delete(Path.Combine(repository.WorkTree, "src"), recursive: true);
        var arriving = Path.Combine(repository.WorkTree, "dist", $"{ArrivingFiles.Name}-1");
        foreach (var (path, content) in new[] { ("art/one.js", "in a directory"), ("dist/app.js", "ignored"), ($"dist/{ArrivingFiles.Name}-1", "ha") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repository.WorkTree, path))!);
            await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, path), content);
        }

        var before = await repository.TreeFilesAsync(CancellationToken.None);
        var kept = await repository.RestoreAsync(published, "kept", published, CancellationToken.None);

        (await repository.TreeFilesAsync(CancellationToken.None)).ShouldBe(await repository.FilesOfAsync(published, CancellationToken.None), ignoreOrder: true);
        (await repository.FilesOfAsync(kept.Sha, CancellationToken.None)).ShouldBe(before, ignoreOrder: true);
        kept.Kept.ShouldBeTrue();
        File.Exists(arriving).ShouldBeTrue();
        (await repository.HeadAsync(CancellationToken.None)).ShouldBe(published, "what is kept is beside the branch, never on it");
    }

    private static IReadOnlyList<string> Kept(AppRepository repository) =>
    [
        .. new DirectoryInfo(repository.GitDirectory).EnumerateFiles("*", SearchOption.AllDirectories)
            .Select(file => $"{file.FullName} {file.Length} {file.LastWriteTimeUtc.Ticks}").Order(StringComparer.Ordinal)
    ];

    private async Task<AppRepository> RepositoryAsync(params (string Path, string Content)[] files)
    {
        var repository = new AppRepository(Path.Combine(_root.FullName, "git"), Path.Combine(_root.FullName, "tree"));
        await repository.InitAsync(CancellationToken.None);
        foreach (var (path, content) in files)
        {
            var file = Path.Combine(repository.WorkTree, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, content);
        }

        return repository;
    }
}