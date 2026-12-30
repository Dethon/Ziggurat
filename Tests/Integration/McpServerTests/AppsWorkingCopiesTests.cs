using Domain.DTOs.Channel;
using McpServerApps.Store;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Two conversations of one person at one published app: each changes it at the same path, on files of its own, and
// publishes its own work alone.
public sealed class AppsWorkingCopiesTests : IAsyncLifetime
{
    private AppsServer _server = null!;
    private AppsConversation _one = null!;
    private AppsConversation _other = null!;

    // Published, with a page and a script no two of these tests' changes share a line of.
    public async Task InitializeAsync()
    {
        _server = await AppsServer.StartAsync();
        _one = _server.Conversation(AppsServer.Her, "one");
        _other = _server.Conversation(AppsServer.Her, "other");
        await _one.WriteAsync("/glucose/app.json", AppsServer.Manifest());
        await _one.WriteAsync("/glucose/index.html", "<h1>One</h1>\n<p>first</p>\n<p>second</p>\n<p>third</p>\n<footer>end</footer>\n");
        await _one.WriteAsync("/glucose/old.js", "1");
        await _one.RunAsync("glucose", "./publish");
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<BuiltApp> AppAsync() =>
        (await _server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).ShouldHaveSingleItem();

    [Fact]
    public async Task WhatOneConversationChanges_NoOtherSees()
    {
        await _one.EditAsync("/glucose/index.html", "One", "Uno");
        await _one.WriteAsync("/glucose/new.js", "2");
        await _one.RemoveAsync("/glucose/old.js");
        await _one.CopyAsync("/glucose/new.js", "/glucose/lib/copied.js");
        await _one.MoveAsync("/glucose/new.js", "/glucose/moved.js");

        (await _one.ReadAsync("/glucose/index.html"))!.ShouldContain("Uno");
        (await _one.ReadAsync("/glucose/old.js")).ShouldBeNull();
        (await _one.ReadAsync("/glucose/moved.js")).ShouldBe("2");
        (await _one.ReadAsync("/glucose/lib/copied.js")).ShouldBe("2");

        (await _other.ReadAsync("/glucose/index.html"))!.ShouldContain("One");
        (await _other.ReadAsync("/glucose/old.js")).ShouldBe("1");
        (await _other.ReadAsync("/glucose/moved.js")).ShouldBeNull();
        (await _other.ReadAsync("/glucose/lib/copied.js")).ShouldBeNull();
        (await _other.RunAsync("glucose", "./diff")).ShouldStartWith("the working files match ");
    }

    [Fact]
    public async Task APublish_ServesItsOwnConversationsWorkAlone_AndTheOthersStaysTheirs()
    {
        await _one.WriteAsync("/glucose/one.js", "one");
        await _other.WriteAsync("/glucose/other.js", "other");

        await _one.RunAsync("glucose", "./publish");

        var app = await AppAsync();
        var served = await _server.Store.Repository(app).FilesOfAsync(app.PublishedCommit!, CancellationToken.None);
        served.Keys.ShouldBe(["app.json", "index.html", "old.js", "one.js"], ignoreOrder: true);
        (await _other.ReadAsync("/glucose/other.js")).ShouldBe("other");
        (await _other.ReadAsync("/glucose/one.js")).ShouldBeNull();
        (await _one.ReadAsync("/glucose/one.js")).ShouldBe("one");
    }

    // Whoever has nothing of their own sees what is served, whoever published it, the publisher afterwards included.
    [Fact]
    public async Task AConversationWithNoChanges_SeesWhatIsServed()
    {
        await _one.WriteAsync("/glucose/one.js", "one");
        await _one.RunAsync("glucose", "./publish");

        (await _other.ReadAsync("/glucose/one.js")).ShouldBe("one");
        await _other.WriteAsync("/glucose/one.js", "other's");
        await _other.RunAsync("glucose", "./publish");

        (await _one.ReadAsync("/glucose/one.js")).ShouldBe("other's");
    }

    // A side chat, as a schedule's fire, works in the workspace of the conversation it belongs to.
    [Fact]
    public async Task ASideChat_WorksInItsMainChatsCopy()
    {
        var side = _server.Conversation(AppsServer.Her, "side", sideOf: "one");
        await _one.WriteAsync("/glucose/one.js", "one");

        (await side.ReadAsync("/glucose/one.js")).ShouldBe("one");
        await side.WriteAsync("/glucose/side.js", "side");

        (await _one.ReadAsync("/glucose/side.js")).ShouldBe("side");
        (await _other.ReadAsync("/glucose/side.js")).ShouldBeNull();
    }

    // Before there is a version to make a copy from, an app goes on in whichever conversation it is talked of.
    [Fact]
    public async Task AnAppNeverPublished_IsEverybodysToGoOnWith()
    {
        await _one.WriteAsync("/meals/app.json", AppsServer.Manifest("Meals"));
        await _other.WriteAsync("/meals/index.html", "<h1>Meals</h1>");

        (await _one.ReadAsync("/meals/index.html"))!.ShouldContain("Meals");
        await _one.RunAsync("meals", "./publish");
        await _other.WriteAsync("/meals/index.html", "<h1>Mine</h1>");

        (await _one.ReadAsync("/meals/index.html"))!.ShouldContain("Meals");
    }

    // A change that was refused is no work to keep: its conversation goes on seeing what is served.
    [Fact]
    public async Task ARefusedChange_MakesNoCopy()
    {
        (await _one.EditAsync("/glucose/index.html", "nowhere in it", "x"))["errorCode"].ShouldNotBeNull();
        (await _one.CallAsync("fs_create", new()
        {
            ["path"] = "/glucose/index.html", ["content"] = "x", ["overwrite"] = false, ["createDirectories"] = true
        }))["errorCode"].ShouldNotBeNull();

        await _other.EditAsync("/glucose/index.html", "One", "Two");
        await _other.RunAsync("glucose", "./publish");

        (await _one.ReadAsync("/glucose/index.html"))!.ShouldContain("Two");
    }

    [Fact]
    public async Task APublishOfNothingChangedHere_ServesWhatIsServed_AndNotTheOthersWork()
    {
        await _other.WriteAsync("/glucose/other.js", "other");
        var before = (await AppAsync()).PublishedCommit;

        (await _one.RunAsync("glucose", "./publish")).ShouldStartWith("nothing changed since ");

        (await AppAsync()).PublishedCommit.ShouldBe(before);
        (await _one.RunAsync("glucose", "./history")).Split('\n').Count(line => line.Contains("Publish from")).ShouldBe(1);
    }

    // Many files at once, as a sandbox command writes them: the first makes the copy and none is lost to it.
    [Fact]
    public async Task ManyFirstWritesAtOnce_AreAllInTheOneCopy()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(n => _one.WriteAsync($"/glucose/{n:00}.js", $"{n}")));

        (await _one.RunAsync("glucose", "./diff")).ShouldContain("in 20 files:");
    }

    // What was published since is somebody else's work, which publishing these files whole would take away.
    [Fact]
    public async Task AConversationBehind_PublishesOnlyOnceItHasTheOthersWork()
    {
        await _one.EditAsync("/glucose/index.html", "first", "primero");
        await _one.WriteAsync("/glucose/one.js", "one");
        await _other.EditAsync("/glucose/index.html", "third", "tercero");
        await _other.RemoveAsync("/glucose/old.js");
        await _one.RunAsync("glucose", "./publish");
        var served = (await AppAsync()).PublishedCommit!;

        var refused = await _other.RefusedAsync("glucose", "./publish");
        (await AppAsync()).PublishedCommit.ShouldBe(served);
        var updated = await _other.RunAsync("glucose", "./update");

        refused.ShouldStartWith("nothing published: ");
        refused.ShouldContain("./update");
        refused.ShouldContain(served[..7]);
        updated.ShouldContain(served[..7]);
        updated.ShouldNotContain("conflict");
        var page = (await _other.ReadAsync("/glucose/index.html"))!;
        page.ShouldContain("primero");
        page.ShouldContain("tercero");
        (await _other.ReadAsync("/glucose/one.js")).ShouldBe("one");
        (await _other.ReadAsync("/glucose/old.js")).ShouldBeNull();

        (await _other.RunAsync("glucose", "./publish")).ShouldStartWith("published ");
        (await _one.ReadAsync("/glucose/index.html"))!.ShouldBe(page);
    }

    // Both changed one line: neither is chosen for them, and what was not chosen is never served.
    [Fact]
    public async Task AConflict_IsMarkedInTheFile_AndNotPublishedUntilItIsSettled()
    {
        await _other.EditAsync("/glucose/index.html", "second", "zweite");
        await _one.EditAsync("/glucose/index.html", "second", "segundo");
        await _one.RunAsync("glucose", "./publish");

        var updated = await _other.RunAsync("glucose", "./update");
        var marked = (await _other.ReadAsync("/glucose/index.html"))!;
        var refused = await _other.RefusedAsync("glucose", "./publish");

        updated.ShouldContain("index.html");
        updated.ShouldContain("conflict");
        marked.ShouldContain("<<<<<<< this conversation\n<p>zweite</p>\n=======\n<p>segundo</p>\n>>>>>>> published\n");
        refused.ShouldContain("index.html");
        await _other.EditAsync("/glucose/index.html",
            "<<<<<<< this conversation\n<p>zweite</p>\n=======\n<p>segundo</p>\n>>>>>>> published\n", "<p>zweite, segundo</p>\n");
        (await _other.RunAsync("glucose", "./publish")).ShouldStartWith("published ");
        (await _one.ReadAsync("/glucose/index.html"))!.ShouldContain("zweite, segundo");
    }

    // Where no mark can be left the conversation keeps its own, and is told: a picture both changed, a file it changed
    // that is no more, and one it removed that changed, which comes back.
    [Fact]
    public async Task AConflictThatCannotBeMarked_KeepsThisConversationsFile_AndNamesIt()
    {
        await _one.WriteAsync("/glucose/art.svg", "\0one");
        await _one.WriteAsync("/glucose/gone.js", "1\n2\n3\n");
        await _one.WriteAsync("/glucose/dropped.js", "1\n2\n3\n");
        await _one.RunAsync("glucose", "./publish");
        await _other.WriteAsync("/glucose/art.svg", "\0other");
        await _other.WriteAsync("/glucose/gone.js", "1\n2\nthree\n");
        await _other.RemoveAsync("/glucose/dropped.js");
        await _one.WriteAsync("/glucose/art.svg", "\0uno");
        await _one.RemoveAsync("/glucose/gone.js");
        await _one.WriteAsync("/glucose/dropped.js", "one\n2\n3\n");
        await _one.RunAsync("glucose", "./publish");

        var updated = await _other.RunAsync("glucose", "./update");

        updated.ShouldContain("art.svg: both changed it");
        updated.ShouldContain("gone.js: changed here, removed there");
        updated.ShouldContain("dropped.js: removed here, changed there");
        (await _other.ReadAsync("/glucose/art.svg")).ShouldBe("\0other");
        (await _other.ReadAsync("/glucose/gone.js")).ShouldBe("1\n2\nthree\n");
        (await _other.ReadAsync("/glucose/dropped.js")).ShouldBe("one\n2\n3\n");
        (await _other.RunAsync("glucose", "./publish")).ShouldStartWith("published ");
    }

    // A build is made of the source, so two of them have nothing to merge, and either one alone would leave the other
    // conversation's work out of what is served.
    [Theory]
    [InlineData(""" "scripts":{"build":"vite build"} """, "")]
    [InlineData(""" "private":true """, "node_modules/\ndist/\n")]
    public async Task ABuild_IsNotMerged_ButMadeAgainBeforeAPublish(string package, string ignored)
    {
        await _one.WriteAsync("/meals/app.json",
            """{"name":"Meals","accentColor":"#e9601f","description":"Meals.","root":"dist"}""");
        await _one.WriteAsync("/meals/package.json", $"{{{package}}}");
        await _one.WriteAsync("/meals/.gitignore", ignored);
        await _one.WriteAsync("/meals/src/one.js", "1");
        await _one.WriteAsync("/meals/dist/index.html", "<script src=\"index-1.js\"></script>");
        await _one.RunAsync("meals", "./publish");
        await _other.WriteAsync("/meals/src/other.js", "2");
        await _other.WriteAsync("/meals/dist/index.html", "<script src=\"index-2.js\"></script>");
        await _one.WriteAsync("/meals/src/one.js", "one");
        await _one.WriteAsync("/meals/dist/index.html", "<script src=\"index-3.js\"></script>");
        await _one.RunAsync("meals", "./publish");

        var updated = await _other.RunAsync("meals", "./update");
        var refused = await _other.RefusedAsync("meals", "./publish");
        await _other.WriteAsync("/meals/dist/index.html", "<script src=\"index-4.js\"></script>");

        updated.ShouldNotContain("conflict");
        updated.ShouldContain("dist/");
        (await _other.ReadAsync("/meals/src/one.js")).ShouldBe("one");
        (await _other.ReadAsync("/meals/src/other.js")).ShouldBe("2");
        refused.ShouldContain("the root 'dist'");
        (await _other.RunAsync("meals", "./publish")).ShouldStartWith("published ");
    }

    // What an update did to the files can be taken back, as a restore can.
    [Fact]
    public async Task AnUpdate_KeepsWhatTheFilesHeld()
    {
        await _other.EditAsync("/glucose/index.html", "second", "zweite");
        var mine = await _other.ReadAsync("/glucose/index.html");
        await _one.EditAsync("/glucose/index.html", "second", "segundo");
        await _one.RunAsync("glucose", "./publish");

        var updated = await _other.RunAsync("glucose", "./update");
        var kept = System.Text.RegularExpressions.Regex.Match(updated, "\\./restore ([0-9a-f]{7,})").Groups[1].Value;
        await _other.RunAsync("glucose", $"./restore {kept}");

        (await _other.ReadAsync("/glucose/index.html")).ShouldBe(mine);
        (await _other.RefusedAsync("glucose", "./publish")).ShouldContain("./update", customMessage: "it is as far behind as it was");
    }

    [Fact]
    public async Task AnUpdateOfFilesNotBehind_ChangesNothing()
    {
        (await _other.RunAsync("glucose", "./update")).ShouldContain("nothing to update");
        await _other.WriteAsync("/glucose/other.js", "other");

        (await _other.RunAsync("glucose", "./update")).ShouldContain("nothing to update");

        (await _other.ReadAsync("/glucose/other.js")).ShouldBe("other");
    }

    // Edits that came to nothing are no reason to refuse a publish, nor to go on showing a version nobody serves.
    [Fact]
    public async Task ChangesThatWereUndone_LeaveNothingToPublish_AndTheServedVersionToSee()
    {
        await _other.WriteAsync("/glucose/other.js", "other");
        await _other.RemoveAsync("/glucose/other.js");
        await _one.WriteAsync("/glucose/one.js", "one");
        await _one.RunAsync("glucose", "./publish");

        (await _other.RunAsync("glucose", "./publish")).ShouldStartWith("nothing changed since ");

        (await _other.ReadAsync("/glucose/one.js")).ShouldBe("one");
    }

    // An address of its own for each, which stays: what it serves is what that conversation sees, its published work and
    // the others' once it has none of its own.
    [Fact]
    public async Task APreview_ServesWhatItsConversationSees()
    {
        await _one.EditAsync("/glucose/index.html", "One", "Uno");

        (await PreviewedAsync(_one)).ShouldContain("Uno");
        (await PreviewedAsync(_other)).ShouldContain("One");
        (await PreviewedAsync(null)).ShouldContain("One");

        await _one.RunAsync("glucose", "./publish");

        (await PreviewedAsync(_one)).ShouldContain("Uno");
        (await PreviewedAsync(_other)).ShouldContain("Uno");
        (await PreviewedAsync(null)).ShouldContain("Uno");
    }

    [Fact]
    public async Task AWorkingCopysPreview_OpensForItsAuthorAlone()
    {
        await _one.EditAsync("/glucose/index.html", "One", "Uno");
        var host = _server.PreviewOf("glucose", (await AppAsync()).Id, _one.Turn);

        (await _server.GetAsync(host, "/", _server.SessionFor(AppsServer.Him, host))).StatusCode.ShouldBe(System.Net.HttpStatusCode.NotFound);
    }

    private async Task<string> PreviewedAsync(AppsConversation? of)
    {
        var id = (await AppAsync()).Id;
        var host = of is null
            ? global::Domain.Apps.AppOrigin.PreviewOf(id, null).Host("glucose", AppsServer.AppsDomain)
            : _server.PreviewOf("glucose", id, of.Turn);
        var page = await _server.GetAsync(host, "/", _server.SessionFor(AppsServer.Her, host));
        return await page.Content.ReadAsStringAsync();
    }
}