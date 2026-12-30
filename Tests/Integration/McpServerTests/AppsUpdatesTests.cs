using Domain.Apps;
using Shouldly;

namespace Tests.Integration.McpServerTests;

// A conversation whose files another one's publish left behind: refused its own until ./update has brought that in.
public sealed class AppsUpdatesTests : AppsWorkingCopiesBase
{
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

    // Taken elsewhere or left and come back to, a conflict nobody settled is one still.
    [Fact]
    public async Task MarksThatWereKept_AreNoMorePublishedWhereTheyAreRestored()
    {
        await _other.EditAsync("/glucose/index.html", "second", "zweite");
        await _one.EditAsync("/glucose/index.html", "second", "segundo");
        await _one.RunAsync("glucose", "./publish");
        await _other.RunAsync("glucose", "./update");

        var left = await _other.RunAsync("glucose", "./restore");
        var kept = System.Text.RegularExpressions.Regex.Match(left, "kept as ([0-9a-f]{7,})").Groups[1].Value;
        await _other.RunAsync("glucose", $"./restore {kept}");
        await _one.RunAsync("glucose", $"./restore {WorkingCopyName.Of(_other.Turn.Workspace)}");

        (await _other.RefusedAsync("glucose", "./publish")).ShouldContain("index.html still has the marks");
        (await _one.RefusedAsync("glucose", "./publish")).ShouldContain("index.html still has the marks");
    }
}