using System.Security.Cryptography;
using Domain.Apps;
using McpServerApps.Store;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// How working copies are kept on the server's volume: what they count for, and what a server stopped midway, or one from
// before there were any, leaves behind.
public sealed class AppsCopiesKeptTests : AppsWorkingCopiesBase
{
    // The unpublished edits every app had in its one tree when this shipped: no conversation's any more, and nobody's to
    // lose. Many at once find them, and one of them settles it.
    [Fact]
    public async Task WorkFromBeforeThereWereCopies_IsKeptAsACommit_AndTheServedVersionSeen()
    {
        var app = await AppAsync();
        await File.WriteAllTextAsync(Path.Combine(_server.Store.Shared(app).Repository.WorkTree, "draft.js"), "draft");
        await _server.Store.SaveAsync(app with { TreeCommit = null }, CancellationToken.None);

        var seen = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(i => _server.Conversation(AppsServer.Her, $"{i}").ReadAsync("/glucose/draft.js")));

        seen.ShouldAllBe(draft => draft == null);
        var kept = (await _one.RunAsync("glucose", "./history")).Split('\n').Single(line => line.Contains("never published"));
        await _one.RunAsync("glucose", $"./restore {kept.Trim().Split(' ')[0]}");
        (await _one.ReadAsync("/glucose/draft.js")).ShouldBe("draft");
        (await _one.RunAsync("glucose", "./publish")).ShouldStartWith("published ");
    }

    // Stopped between the two renames of a publish, the shared files are nowhere: the commit still has them.
    [Fact]
    public async Task SharedFilesAServerLostAsItPublished_AreMadeAgainOfTheServedCommit()
    {
        var app = await AppAsync();
        Directory.Delete(_server.Store.Shared(app).Repository.WorkTree, recursive: true);
        await _server.Store.SaveAsync(app with { TreeCommit = null }, CancellationToken.None);

        (await _other.ReadAsync("/glucose/old.js")).ShouldBe("1");
        (await _other.RunAsync("glucose", "./diff")).ShouldStartWith("the working files match ");
    }

    // A copy is one once its record is written, so what was made of half of one is made again whole.
    [Fact]
    public async Task ACopyAServerStoppedMaking_IsNone()
    {
        var app = await AppAsync();
        var half = Path.Combine(_server.Store.CopiesDirectory(app), WorkingCopyName.Of(_one.Turn.Workspace), "tree");
        Directory.CreateDirectory(half);
        await File.WriteAllTextAsync(Path.Combine(half, "half.js"), "half");

        (await _one.ReadAsync("/glucose/half.js")).ShouldBeNull();
        await _one.WriteAsync("/glucose/one.js", "one");

        (await _one.ReadAsync("/glucose/half.js")).ShouldBeNull();
        (await _one.ReadAsync("/glucose/old.js")).ShouldBe("1");
    }

    // An app's quota is of the app: that many conversations are at work on it is nothing the household can mend.
    [Fact]
    public async Task ACopy_CountsForWhatItChangedAlone()
    {
        await _one.WriteAsync("/glucose/big.txt", Convert.ToBase64String(RandomNumberGenerator.GetBytes(192 * 1024)));
        await _one.RunAsync("glucose", "./publish");
        var app = await AppAsync();
        var before = _server.Store.SizeOf(app);

        await _one.WriteAsync("/glucose/one.js", new string('1', 1000));
        await _other.WriteAsync("/glucose/other.js", new string('2', 2000));

        _server.Store.SizeOf(app).ShouldBe(before + 3000);
    }

    // The files that were published are the shared ones, and no copy is left of them.
    [Fact]
    public async Task APublishedOrEndedCopy_LeavesNothingBehind()
    {
        await _one.WriteAsync("/glucose/one.js", "one");
        await _other.WriteAsync("/glucose/other.js", "other");
        await _one.RunAsync("glucose", "./publish");
        await _other.RunAsync("glucose", "./restore");

        var app = await AppAsync();
        Directory.GetFileSystemEntries(_server.Store.CopiesDirectory(app)).ShouldBeEmpty();
        (await _server.Copies.ListAsync(app, CancellationToken.None)).ShouldBeEmpty();
        app.TreeCommit.ShouldBe(app.PublishedCommit);
        (await _server.Store.Shared(app).Repository.DifferencesAsync(app.PublishedCommit!, CancellationToken.None)).ShouldBeEmpty();
    }
}