using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs.FileSystem;
using Domain.DTOs.WebChat;
using Domain.Tools;
using McpServerApps.Vfs;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A built app's versions, through the action files its directory holds, run on the mount itself so a
// household with no sandbox has them: publish commits the working tree and serves it, history lists
// the commits with the served one marked, rollback serves an earlier one without rewriting anything, diff and
// restore hold the working files against a commit.
public class AppsPublishingTests
{
    [Fact]
    public async Task Publish_CommitsTheWorkingTree_AndAnswersTheAppsLink()
    {
        await using var server = await AppsServer.StartAsync();
        var note = await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Hi</h1>");

        var published = await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
        var link = Regex.Match(note, @"https://glucose-[a-z0-9]{6}\.apps\.test/").Value;
        Stdout(published).ShouldContain($"the app is served at {link}");
        var history = Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history"));
        history.ShouldHaveSingleItem().ShouldStartWith("* ");
        history[0].ShouldEndWith("(served)");
    }

    // The bare name a listing shows runs the same action as ./name.
    [Fact]
    public async Task PublishingAgainUnchanged_CommitsNothing_AndKeepsServingTheSameCommit()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        var again = await server.ExecAsync(AppsServer.Her, "/glucose/publish", "publish");

        Stdout(again).ShouldStartWith("nothing changed since ");
        Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history")).Count.ShouldBe(1);
    }

    // An npm project's .gitignore names its build output, which is exactly what the app serves.
    [Fact]
    public async Task Publish_CommitsWhatTheTreesOwnGitignoreNames()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/.gitignore", "dist/\n");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await server.CreateAsync(AppsServer.Her, "/glucose/dist/index.html", "<h1>Built</h1>");

        var published = await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        Stdout(published).ShouldStartWith("published ", customMessage: published.ToJsonString());
    }

    [Fact]
    public async Task Rollback_ServesAnEarlierCommit_WithoutRewritingHistory()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>One</h1>");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Two</h1>", overwrite: true);
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var first = Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history"))[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

        var rolledBack = await server.ExecAsync(AppsServer.Her, "/glucose", $"./rollback {first}");

        rolledBack["exitCode"]!.GetValue<int>().ShouldBe(0, rolledBack.ToJsonString());
        var history = Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history"));
        history.Count.ShouldBe(2);
        history[0].ShouldStartWith("  ");
        history[1].ShouldStartWith($"* {first}");
        // Nothing of the conversation's own is there, so what it sees is what is served.
        (await server.ReadAsync(AppsServer.Her, "/glucose/index.html")).ShouldContain("One");
        Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history --limit 1")).ShouldHaveSingleItem();
    }

    // What the working files hold beside what is served is nowhere else to be seen: a rollback leaves them as they
    // are, and one asked for on prod as "back to the last published state" was answered so (2026-12-29).
    [Fact]
    public async Task Diff_NamesWhatTheWorkingFilesHoldThatTheServedCommitDoesNot()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>One</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/old.js", "1");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var served = await ServedAsync(server);

        var same = await server.ExecAsync(AppsServer.Her, "/glucose", "./diff");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Two</h1>", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/glucose/new.js", "2");
        await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose/old.js" }, AppsServer.TurnOf(AppsServer.Her));
        var differs = await server.ExecAsync(AppsServer.Her, "/glucose", "./diff");

        Lines(same).ShouldBe([$"the working files match {served} (served)"]);
        differs["exitCode"]!.GetValue<int>().ShouldBe(0, differs.ToJsonString());
        Lines(differs).ShouldBe(
            [$"the working files differ from {served} (served) in 3 files:", "changed  index.html", "added    new.js", "missing  old.js"]);
    }

    [Fact]
    public async Task Diff_AgainstAnEarlierCommit_IsOfThatOne()
    {
        await using var server = await AppsServer.StartAsync();
        var first = await PublishedTwiceAsync(server);

        var differs = await server.ExecAsync(AppsServer.Her, "/glucose", $"./diff {first}");

        Lines(differs).ShouldBe([$"the working files differ from {first} in 1 file:", "changed  index.html"]);
    }

    // A tree of thousands that differs whole would fill the conversation.
    [Fact]
    public async Task Diff_OfMoreFilesThanItLists_CountsTheRest()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).ShouldHaveSingleItem();
        Enumerable.Range(0, 53).ToList().ForEach(n => File.WriteAllText(Path.Combine(server.Store.Repository(app).WorkTree, $"{n:00}.js"), "1"));

        var lines = Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./diff"));

        lines[0].ShouldEndWith("in 53 files:");
        lines.Count.ShouldBe(52);
        lines[^1].ShouldBe("and 3 more");
    }

    // What the person asked for on prod: the files as they were published, whatever was done to them since. What
    // they held is nobody's to lose, so it is a commit of its own that the next restore can name.
    [Fact]
    public async Task Restore_PutsTheWorkingFilesBackToTheServedCommit_AndKeepsWhatTheyHeld()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>One</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/old.js", "1");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var served = await ServedAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Two</h1>", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/glucose/new.js", "2");
        await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose/old.js" }, AppsServer.TurnOf(AppsServer.Her));

        var restored = await server.ExecAsync(AppsServer.Her, "/glucose", "./restore");

        restored["exitCode"]!.GetValue<int>().ShouldBe(0, restored.ToJsonString());
        var lines = Lines(restored);
        lines[0].ShouldBe($"the working files are back to {served} (served), and what is served is unchanged; 3 files differed:");
        lines.Skip(1).Take(3).ShouldBe(["changed  index.html", "added    new.js", "missing  old.js"]);
        Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./diff")).ShouldBe([$"the working files match {served} (served)"]);
        (await server.ReadAsync(AppsServer.Her, "/glucose/index.html")).ShouldContain("One");

        var kept = Regex.Match(lines[4], @"^what they held is kept as ([0-9a-f]+), never published: \./restore \1 brings it back$").Groups[1].Value;
        kept.ShouldNotBeEmpty(lines[4]);
        var history = Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history"));
        history.Count.ShouldBe(2);
        history[0].ShouldStartWith($"  {kept}");
        history[0].ShouldEndWith("(kept by ./restore, never published)");
        history[1].ShouldStartWith($"* {served}");

        await server.ExecAsync(AppsServer.Her, "/glucose", $"./restore {kept}");
        (await server.ReadAsync(AppsServer.Her, "/glucose/index.html")).ShouldContain("Two");
        (await server.ReadAsync(AppsServer.Her, "/glucose/new.js")).ShouldContain("2");
    }

    // Files that are a commit already are kept by it: a second one would say of a published version that it never was.
    [Fact]
    public async Task Restore_OfFilesACommitHolds_KeepsNothingMore()
    {
        await using var server = await AppsServer.StartAsync();
        var first = await PublishedTwiceAsync(server);
        var second = await ServedAsync(server);

        var same = await server.ExecAsync(AppsServer.Her, "/glucose", "./restore");
        var earlier = await server.ExecAsync(AppsServer.Her, "/glucose", $"./restore {first}");

        Lines(same).ShouldBe([$"the working files match {second} (served) already: nothing changed"]);
        Lines(earlier)[^1].ShouldBe($"what they held is {second}: ./restore {second} brings it back");
        (await server.ReadAsync(AppsServer.Her, "/glucose/index.html")).ShouldContain("One");
        Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history")).Count.ShouldBe(2);
        (await ServedAsync(server)).ShouldBe(second);
    }

    // A publish judges what it serves, and nothing judged these: a page loading unpinned code would be served as
    // one that passed. Restored and published, they are judged as any others.
    [Fact]
    public async Task AKeptCommit_IsServedByAPublishAlone()
    {
        await using var server = await AppsServer.StartAsync();
        await PublishedTwiceAsync(server);
        var served = await ServedAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Three</h1>", overwrite: true);
        await server.ExecAsync(AppsServer.Her, "/glucose", "./restore");
        var kept = Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history"))[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

        var refused = await server.ExecAsync(AppsServer.Her, "/glucose", $"./rollback {kept}");
        var stillServed = await ServedAsync(server);
        await server.ExecAsync(AppsServer.Her, "/glucose", $"./restore {kept}");
        var published = await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldContain($"{kept} was never published");
        stillServed.ShouldBe(served);
        Stdout(published).ShouldStartWith("published ", customMessage: published.ToJsonString());
        (await ServedAsync(server)).ShouldNotBe(kept);
    }

    // Read as "the app is back as it was", a rollback left an agent's edits where they were on prod.
    [Fact]
    public async Task ARollback_LeavesUnpublishedWork_AndSaysSo()
    {
        await using var server = await AppsServer.StartAsync();
        var first = await PublishedTwiceAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/new.js", "3");

        var rolled = Stdout(await server.ExecAsync(AppsServer.Her, "/glucose", $"./rollback {first}"));
        var again = Stdout(await server.ExecAsync(AppsServer.Her, "/glucose", $"./rollback {first}"));

        rolled.ShouldStartWith($"serving {first} ");
        rolled.ShouldContain("the working files are left as they are: ./restore puts them back to this commit, ./publish serves them");
        again.ShouldStartWith($"already serving {first} ");
        again.ShouldContain("the working files are left as they are");
        (await server.ReadAsync(AppsServer.Her, "/glucose/new.js")).ShouldContain("3");
        // This conversation chose the version served, so its files are not behind by it.
        Stdout(await server.ExecAsync(AppsServer.Her, "/glucose", "./publish")).ShouldStartWith("published ");
    }

    // With nothing unpublished the working files are what is served, the version rolled back to, and the one left is
    // named for whoever is to mend it.
    [Fact]
    public async Task ARollback_WithNothingUnpublished_NamesTheVersionToGoOnFrom()
    {
        await using var server = await AppsServer.StartAsync();
        var first = await PublishedTwiceAsync(server);
        var second = await ServedAsync(server);

        var rolled = Stdout(await server.ExecAsync(AppsServer.Her, "/glucose", $"./rollback {first}"));

        rolled.ShouldContain($"the working files are this commit's: ./restore {second} goes on from the version this replaced");
        await server.ExecAsync(AppsServer.Her, "/glucose", $"./restore {second}");
        (await server.ReadAsync(AppsServer.Her, "/glucose/index.html")).ShouldContain("Two");
        (await server.ExecAsync(AppsServer.Her, "/glucose", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        (await ServedAsync(server)).ShouldBe(second);
    }

    // Before the first publish there is no version to compare with or go back to, and a revision is refused as a
    // rollback's is.
    [Theory]
    [InlineData("diff", false, "", "nothing is published yet")]
    [InlineData("diff", true, " deadbeef", "./history lists them")]
    [InlineData("diff", true, " HEAD index.html", "usage: ./diff [rev]")]
    [InlineData("restore", false, "", "nothing is published yet")]
    [InlineData("restore", true, " deadbeef", "./history lists them")]
    [InlineData("restore", true, " HEAD index.html", "usage: ./restore [rev]")]
    public async Task ADiffOrARestore_OfNoCommit_SaysWhy(string action, bool published, string args, string said)
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        if (published)
        {
            await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        }

        var refused = await server.ExecAsync(AppsServer.Her, "/glucose", $"./{action}{args}");

        refused["exitCode"]!.GetValue<int>().ShouldNotBe(0, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldContain(said);
    }

    // A call reads the app and then waits its household's turn, which a rename may have first: what it read is
    // not what it writes back.
    [Theory]
    [InlineData("publish")]
    [InlineData("rollback")]
    public async Task AnAppRenamedWhileAnActionWaited_KeepsItsNewName(string action)
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var read = (await server.Store.ListAsync(AppsServer.Her.TenantId, AppsServer.Her, CancellationToken.None)).ShouldHaveSingleItem();
        var first = read.PublishedCommit.ShouldNotBeNull();
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Two</h1>");
        await server.CallAsync("fs_move", new Dictionary<string, object?> { ["sourcePath"] = "/glucose", ["destinationPath"] = "/sugar" },
            AppsServer.TurnOf(AppsServer.Her));

        var result = await server.Actions.RunAsync(
            read, "/glucose", action, action == "rollback" ? [first] : [], new AppActions.Caller(AppsServer.TurnOf(AppsServer.Her).Workspace, "jonas", null, null), CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.Stdout.ShouldContain("https://sugar-");
        var now = (await server.Store.FindAsync(read.Id, CancellationToken.None)).ShouldNotBeNull();
        now.Slug.ShouldBe("sugar");
        (now.PublishedCommit == first).ShouldBe(action == "rollback");
    }

    // And one deleted meanwhile is not brought back half-made.
    [Theory]
    [InlineData("publish")]
    [InlineData("restore")]
    public async Task AnAppDeletedWhileAnActionWaited_IsSaidToBeGone(string action)
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var read = (await server.Store.ListAsync(AppsServer.Her.TenantId, AppsServer.Her, CancellationToken.None)).ShouldHaveSingleItem();
        await server.Store.DeleteAsync(read);

        var result = await server.Actions.RunAsync(
            read, "/glucose", action, [], new AppActions.Caller(AppsServer.TurnOf(AppsServer.Her).Workspace, "jonas", null, null), CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
    }

    // A revision is the model's text: only a commit of this app is served, and nothing it writes
    // reaches git as an option.
    [Theory]
    [InlineData("--output=/tmp/x")]
    [InlineData("deadbeef")]
    [InlineData("main@{1}")]
    public async Task ARevisionThatIsNoCommitOfTheApp_IsRefused(string revision)
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        var refused = await server.ExecAsync(AppsServer.Her, "/glucose", $"./rollback {revision}");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldContain("./history lists them");
    }

    // Outside code is pinned by version and hash in every page the app serves, nested ones too, and
    // nothing is committed or served while one is not. A page outside the served root is the agent's
    // source, never loaded by a person, so it is not held to it.
    [Fact]
    public async Task Publish_RefusesAServedPageLoadingUnpinnedOutsideCode_NamingEach()
    {
        await using var server = await AppsServer.StartAsync();
        await server.CreateAsync(AppsServer.Her, "/glucose/app.json",
            """{"name":"Glucose","accentColor":"#e9601f","description":"Mine.","root":"dist"}""");
        await server.CreateAsync(AppsServer.Her, "/glucose/dist/index.html",
            """<script src="https://cdn.jsdelivr.net/npm/chart.js@4.4.1/dist/chart.umd.min.js"></script>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/dist/week/index.html",
            """<script type="importmap">{"imports":{"preact":"https://esm.sh/preact@10.19.3"}}</script>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/src/index.html", """<script src="https://esm.sh/anything"></script>""");

        var refused = await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        var stderr = refused["stderr"]!.GetValue<string>();
        stderr.ShouldStartWith("nothing published");
        stderr.ShouldContain("index.html: the script https://cdn.jsdelivr.net/npm/chart.js@4.4.1/dist/chart.umd.min.js has no integrity");
        stderr.ShouldContain("week/index.html: the import map names the outside module https://esm.sh/preact@10.19.3");
        stderr.ShouldNotContain("esm.sh/anything");
        Stdout(await server.ExecAsync(AppsServer.Her, "/glucose", "./history")).ShouldStartWith("no commits yet");
    }

    // The icon a manifest names is an SVG the published origin serves: one missing from the served root,
    // or not an SVG at all, refuses the publish naming it, and nothing is committed.
    [Theory]
    [InlineData(null, "is not a file the app serves")]
    [InlineData("<html><body>not a drawing</body></html>", "is not an SVG drawing")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"", "is not an SVG drawing")]
    public async Task Publish_RefusesAnIconThatIsNoSvgItServes(string? content, string words)
    {
        await using var server = await AppsServer.StartAsync();
        await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","root":"dist","icon":"/icon.svg"}""");
        await server.CreateAsync(AppsServer.Her, "/casa/dist/index.html", "<h1>Casa</h1>");
        // Outside the served root it is the agent's source, never served.
        await server.CreateAsync(AppsServer.Her, "/casa/icon.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        if (content is not null)
        {
            await server.CreateAsync(AppsServer.Her, "/casa/dist/icon.svg", content);
        }

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldStartWith("nothing published");
        refused["stderr"]!.GetValue<string>().ShouldContain($"the icon /icon.svg {words}");
        Stdout(await server.ExecAsync(AppsServer.Her, "/casa", "./history")).ShouldStartWith("no commits yet");
    }

    // The instructions a manifest names are what the app's asks are answered with: a file of the commit,
    // anywhere in the repository, within the bound the agent's prompt keeps for them. One missing or over
    // the bound refuses the publish naming it, and nothing is committed.
    [Theory]
    [InlineData(null, "are not a file of the app")]
    [InlineData("over", "are over the 16000 bytes")]
    public async Task Publish_RefusesInstructionsThatAreNoFileOrOverTheBound(string? content, string words)
    {
        await using var server = await AppsServer.StartAsync();
        await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","root":"dist","instructions":"asks/casa.md"}""");
        await server.CreateAsync(AppsServer.Her, "/casa/dist/index.html", "<h1>Casa</h1>");
        if (content is not null)
        {
            await server.CreateAsync(AppsServer.Her, "/casa/asks/casa.md", new string('x', global::Domain.Apps.AppAsks.MaxInstructionsBytes + 1));
        }

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldStartWith("nothing published");
        refused["stderr"]!.GetValue<string>().ShouldContain($"the instructions asks/casa.md {words}");
        Stdout(await server.ExecAsync(AppsServer.Her, "/casa", "./history")).ShouldStartWith("no commits yet");
    }

    // Outside the served root the instructions are the app's source, never served, and publish as any file.
    [Fact]
    public async Task Publish_TakesInstructionsOutsideTheServedRoot()
    {
        await using var server = await AppsServer.StartAsync();
        await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","root":"dist","instructions":"asks/casa.md"}""");
        await server.CreateAsync(AppsServer.Her, "/casa/dist/index.html", "<h1>Casa</h1>");
        await server.CreateAsync(AppsServer.Her, "/casa/asks/casa.md", new string('x', global::Domain.Apps.AppAsks.MaxInstructionsBytes));

        var published = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
    }

    // A background script is read from the commit at each run, so a commit never holds one that is no
    // script: missing, a link, empty, not text or over its bound refuses the publish, naming it.
    [Theory]
    [InlineData("missing", "is not a file of the app")]
    [InlineData("link", "is not a file of the app")]
    [InlineData("empty", "is empty")]
    [InlineData("bytes", "is not UTF-8 text")]
    [InlineData("over", "is over the")]
    public async Task Publish_RefusesABackgroundScriptThatIsNone(string what, string words)
    {
        await using var server = await AppsServer.StartAsync();
        var created = await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","root":"dist","background":{"script":"src/background.js","everyMinutes":15}}""");
        await server.CreateAsync(AppsServer.Her, "/casa/dist/index.html", "<h1>Casa</h1>");
        await server.CreateAsync(AppsServer.Her, "/casa/src/other.js", "console.log('other');");
        var app = (await server.Store.FindAsync(AppsServer.IdIn(created["note"]!.GetValue<string>()), CancellationToken.None)).ShouldNotBeNull();
        var source = Path.Combine(server.Store.Repository(app).WorkTree, "src");
        switch (what)
        {
            case "link":
                File.CreateSymbolicLink(Path.Combine(source, "background.js"), Path.Combine(source, "other.js"));
                break;
            case "empty":
                await File.WriteAllTextAsync(Path.Combine(source, "background.js"), " \n ");
                break;
            case "bytes":
                await File.WriteAllBytesAsync(Path.Combine(source, "background.js"), [0xC3, 0x28]);
                break;
            case "over":
                await File.WriteAllTextAsync(Path.Combine(source, "background.js"), new string(' ', server.Settings.Background.MaxScriptBytes) + "1");
                break;
        }

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldStartWith("nothing published");
        refused["stderr"]!.GetValue<string>().ShouldContain($"the background script src/background.js {words}");
        Stdout(await server.ExecAsync(AppsServer.Her, "/casa", "./history")).ShouldStartWith("no commits yet");
    }

    // Outside the served root the script is the app's source: it publishes, and is never served.
    [Fact]
    public async Task Publish_TakesABackgroundScript_AndNeverServesIt()
    {
        await using var server = await AppsServer.StartAsync();
        var created = await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","root":"dist","background":{"script":"src/background.js","everyMinutes":15}}""");
        var host = server.Published("casa", AppsServer.IdIn(created["note"]!.GetValue<string>()));
        await server.CreateAsync(AppsServer.Her, "/casa/dist/index.html", "<h1>Casa</h1>");
        await server.CreateAsync(AppsServer.Her, "/casa/src/background.js", "console.log('hello');");

        (await server.ExecAsync(AppsServer.Her, "/casa", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);

        (await server.GetAsync(host, "/src/background.js", server.SessionFor(AppsServer.Her, host))).StatusCode
            .ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Publish_ServesTheIconsDrawingFromTheServedCommit()
    {
        await using var server = await AppsServer.StartAsync();
        const string drawing = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 8 8\"><rect width=\"8\" height=\"8\"/></svg>";
        var created = await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","icon":"/icon.svg"}""");
        var id = AppsServer.IdIn(created["note"]!.GetValue<string>());
        await server.CreateAsync(AppsServer.Her, "/casa/index.html", "<h1>Casa</h1>");
        await server.CreateAsync(AppsServer.Her, "/casa/icon.svg", drawing);

        var published = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");
        await server.CreateAsync(AppsServer.Her, "/casa/icon.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>", overwrite: true);

        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
        var host = server.Published("casa", id);
        var icon = await server.GetAsync(host, "/_app/icon.svg", server.SessionFor(AppsServer.Her, host));
        (await icon.Content.ReadAsStringAsync()).ShouldBe(SpaceIcon.Badged(Encoding.UTF8.GetBytes(drawing)));
    }

    [Fact]
    public async Task AnythingElse_IsNotFound_NamingTheActions()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");

        var refused = await server.ExecAsync(AppsServer.Her, "/glucose", "npm run build");

        refused["exitCode"]!.GetValue<int>().ShouldBe(127);
        refused["stderr"]!.GetValue<string>().ShouldContain("available: publish, history, rollback");
    }

    // The app published as One and then as Two; the first commit.
    private static async Task<string> PublishedTwiceAsync(AppsServer server)
    {
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>One</h1>");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var first = await ServedAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Two</h1>", overwrite: true);
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        return first;
    }

    private static async Task<string> ServedAsync(AppsServer server) =>
        Lines(await server.ExecAsync(AppsServer.Her, "/glucose", "./history")).Single(line => line.StartsWith("* ", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];

    private static string Stdout(JsonNode exec) => exec["stdout"]!.GetValue<string>();

    private static IReadOnlyList<string> Lines(JsonNode exec) =>
        Stdout(exec).Split('\n', StringSplitOptions.RemoveEmptyEntries);
}