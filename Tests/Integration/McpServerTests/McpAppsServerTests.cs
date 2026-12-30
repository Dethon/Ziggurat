using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.Tools;
using Domain.Tools.Files;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Tests.Unit.McpServerApps;

namespace Tests.Integration.McpServerTests;

// The /apps mount over MCP, as the agent's file tools drive it on a person's turn: who sees which
// apps, creating one by its manifest, what may be written into it, and deleting it.
public class McpAppsServerTests
{
    [Fact]
    public async Task ACallActingForNobody_IsRefused_NeverShownAnEmptyList()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        var guest = new ConversationContext("jonas", "c", "guest", new ReplyTarget("voice", "c"),
            Principal: new Principal("voice", "guest"));

        foreach (var turn in new ConversationContext?[] { null, guest })
        {
            var refused = await server.CallAsync("fs_glob", new Dictionary<string, object?> { ["pattern"] = "**" }, turn);

            refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied, refused.ToJsonString());
        }
    }

    [Fact]
    public async Task WritingTheManifest_CreatesTheApp_ListedForItsAuthorAlone()
    {
        await using var server = await AppsServer.StartAsync();

        var note = await server.AppAsync(AppsServer.Her, "glucose");

        Regex.IsMatch(note, @"https://glucose-[a-z0-9]{6}\.apps\.test/").ShouldBeTrue(note);
        (await server.GlobAsync(AppsServer.Her, "*")).ShouldBe(["/glucose/"]);
        (await server.ReadAsync(AppsServer.Her, "/glucose/app.json")).ShouldContain("Glucose today");
        (await server.GlobAsync(AppsServer.Him, "**")).ShouldBeEmpty();
        (await server.GlobAsync(AppsServer.Neighbour, "**")).ShouldBeEmpty();
        var hisRead = await server.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = "/glucose/app.json" },
            AppsServer.TurnOf(AppsServer.Him));
        hisRead["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound);
    }

    // A slug is unique per author: another member may use the same one, and each gets an app of
    // their own, under ids of their own.
    [Fact]
    public async Task ASlug_IsUniquePerAuthor()
    {
        await using var server = await AppsServer.StartAsync();
        var hers = await server.AppAsync(AppsServer.Her, "glucose");

        var again = await server.CreateAsync(AppsServer.Her, "/glucose/app.json", AppsServer.Manifest(), overwrite: false);
        var his = await server.AppAsync(AppsServer.Him, "glucose");

        again["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.AlreadyExists);
        Id(his).ShouldNotBe(Id(hers));
        server.StoredDirectories(AppsServer.Her).Count.ShouldBe(2);
    }

    // Text goes the way bytes do: a place no file can be is said by the app's path, and an edited file stays in its encoding.
    [Fact]
    public async Task ATextFile_IsPutInItsPlaceAsACopiedOneIs()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/page.html", "\uFEFFold words");

        var under = await server.CreateAsync(AppsServer.Her, "/glucose/page.html/inner.html", "new");
        var edited = await server.CallAsync("fs_edit", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/page.html", ["edits"] = new[] { new Dictionary<string, object?> { ["oldString"] = "old", ["newString"] = "new" } }
        }, AppsServer.TurnOf(AppsServer.Her));

        under["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument, under.ToJsonString());
        under["message"]!.GetValue<string>().ShouldBe("'/glucose/page.html/inner.html' cannot be made: part of its path is a file.");
        edited["status"]!.GetValue<string>().ShouldBe("success", edited.ToJsonString());
        var app = server.StoredDirectories(AppsServer.Her).ShouldHaveSingleItem();
        var kept = Directory.GetFiles(app, "page.html", SearchOption.AllDirectories).ShouldHaveSingleItem();
        (await File.ReadAllBytesAsync(kept)).ShouldBe([0xEF, 0xBB, 0xBF, .. "new words"u8]);
    }

    [Fact]
    public async Task ABrokenManifest_IsRefusedInTheRulesWords_AndNothingIsStored()
    {
        await using var server = await AppsServer.StartAsync();

        var refused = await server.CreateAsync(AppsServer.Her, "/glucose/app.json",
            """{"name":"Glucose","accentColor":"orange","description":"Mine.","connect":["http://api.example.com"]}""");

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        refused["message"]!.GetValue<string>().ShouldContain("#rgb, #rrggbb or #rrggbbaa");
        refused["message"]!.GetValue<string>().ShouldContain("'http://api.example.com' is no bare https origin");
        (await server.GlobAsync(AppsServer.Her, "**")).ShouldBeEmpty();
        server.StoredDirectories(AppsServer.Her).ShouldBeEmpty();
    }

    // A write pattern is judged as every field is, on each way in: a create, an overwrite and an edit naming
    // the apps themselves are each refused in the rule's words, and the kept manifest writes nothing.
    [Fact]
    public async Task AWritePatternUnderApps_IsRefusedOnEveryWayIn()
    {
        await using var server = await AppsServer.StartAsync();
        const string writingApps =
            """{"name":"Glucose","accentColor":"#e9601f","description":"Mine.","writes":["/apps/glucose/publish"]}""";

        var created = await server.CreateAsync(AppsServer.Her, "/glucose/app.json", writingApps);
        await server.AppAsync(AppsServer.Her, "glucose");
        var overwritten = await server.CreateAsync(AppsServer.Her, "/glucose/app.json", writingApps, overwrite: true);
        var edited = await server.CallAsync("fs_edit", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/app.json",
            ["edits"] = new[] { new { oldString = "\"reads\":", newString = "\"writes\":[\"/apps\"],\"reads\":" } }
        }, AppsServer.TurnOf(AppsServer.Her));

        foreach (var refused in new[] { created, overwritten, edited })
        {
            refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument, refused.ToJsonString());
            refused["message"]!.GetValue<string>().ShouldContain("is no write pattern");
        }

        (await server.ReadAsync(AppsServer.Her, "/glucose/app.json")).ShouldNotContain("writes");
    }

    // A person's registered agent resolves for its owner alone, so nobody else could read through an
    // app it built: only the household's own agents make one.
    [Fact]
    public async Task ARegisteredAgentsTurn_CannotCreateAnApp_AndIsToldWhy()
    {
        await using var server = await AppsServer.StartAsync();

        var refused = await server.CallAsync("fs_create", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/app.json", ["content"] = AppsServer.Manifest()
        }, AppsServer.TurnOf(AppsServer.Her, agentId: "custom-ana-1"));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        refused["message"]!.GetValue<string>().ShouldContain("household's own agents");
        server.StoredDirectories(AppsServer.Her).ShouldBeEmpty();
    }

    // An app holds what it is built from and what was copied into it, a font or a wasm among them. What is
    // text there is told by what a file holds: any name that holds text is read, searched and edited, and
    // one that does not is none of those, and an edit leaves it byte for byte.
    [Fact]
    public async Task AFileOfAnApp_IsTextByWhatItHolds_NotByItsName()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/rules.unheard-of", "needle in words");
        byte[] wasm = [0, 97, 115, 109, 1, 0, 0, 0, .. "needle in bytes"u8];
        await server.CallAsync("fs_blob_write", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/engine.js", ["contentBase64"] = Convert.ToBase64String(wasm),
            ["offset"] = 0, ["overwrite"] = false, ["createDirectories"] = true
        }, AppsServer.TurnOf(AppsServer.Her));
        var her = AppsServer.TurnOf(AppsServer.Her);

        (await server.ReadAsync(AppsServer.Her, "/glucose/rules.unheard-of")).ShouldContain("needle in words");
        var read = await server.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = "/glucose/engine.js" }, her);
        var found = await server.CallAsync("fs_search", new Dictionary<string, object?>
        {
            ["query"] = "needle", ["regex"] = false, ["directoryPath"] = "/glucose", ["maxResults"] = 50, ["contextLines"] = 0,
            ["outputMode"] = "Content"
        }, her);
        var edited = await server.CallAsync("fs_edit", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/engine.js", ["edits"] = new[] { new { oldString = "needle", newString = "thread" } }
        }, her);

        read["message"]!.GetValue<string>().ShouldContain("not text", Case.Sensitive, read.ToJsonString());
        found["results"]!.AsArray().Select(r => r!["file"]!.GetValue<string>()).ShouldBe(["/glucose/rules.unheard-of"], found.ToJsonString());
        edited["message"]!.GetValue<string>().ShouldContain("not text", Case.Sensitive, edited.ToJsonString());
        Convert.FromBase64String((await server.CallAsync("fs_blob_read",
                new Dictionary<string, object?> { ["path"] = "/glucose/engine.js", ["offset"] = 0, ["length"] = 1024 }, her))
            ["contentBase64"]!.GetValue<string>()).ShouldBe(wasm);
    }

    [Fact]
    public async Task WritesUnderNodeModules_AreRefused_TextAndBinaryAlike()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");

        var text = await server.CreateAsync(AppsServer.Her, "/glucose/node_modules/react/index.js", "export {}");
        var binary = await server.CallAsync("fs_blob_write", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/web/node_modules/x.wasm", ["contentBase64"] = Convert.ToBase64String([0, 97, 115, 109]),
            ["offset"] = 0, ["overwrite"] = false, ["createDirectories"] = true
        }, AppsServer.TurnOf(AppsServer.Her));

        text["message"]!.GetValue<string>().ShouldContain("node_modules");
        binary["message"]!.GetValue<string>().ShouldContain("node_modules");
        // The way out is the build the skill teaches, by the sandbox command's own name: the source stays
        // in the app, so no hint sends only a build here.
        text["hint"]!.GetValue<string>().ShouldContain($"`{TaughtBuild.Build} <slug>`");
        binary["hint"]!.GetValue<string>().ShouldContain($"`{TaughtBuild.Build} <slug>`");
        (await server.GlobAsync(AppsServer.Her, "**/node_modules/**")).ShouldBeEmpty();
    }

    // An app's history is kept outside its working tree; nothing named .git is written into one, so no
    // write can reach git's hooks or configuration.
    [Theory]
    [InlineData("/glucose/.git/config")]
    [InlineData("/glucose/web/.git/HEAD")]
    public async Task NothingNamedGit_IsWrittenIntoAnApp(string path)
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");

        var text = await server.CreateAsync(AppsServer.Her, path, "[core]");
        var binary = await server.CallAsync("fs_blob_write", new Dictionary<string, object?>
        {
            ["path"] = path, ["contentBase64"] = Convert.ToBase64String([1, 2, 3]),
            ["offset"] = 0, ["overwrite"] = true, ["createDirectories"] = true
        }, AppsServer.TurnOf(AppsServer.Her));

        text["message"]!.GetValue<string>().ShouldContain("Nothing named .git");
        binary["message"]!.GetValue<string>().ShouldContain("Nothing named .git");
        (await server.GlobAsync(AppsServer.Her, "**")).ShouldNotContain(entry => entry.Contains(".git"));
    }

    // Build output arrives a chunk at a time, as a copy from the sandbox streams it, and reads back
    // byte for byte.
    [Fact]
    public async Task ABinaryFile_IsWrittenInChunks_AndReadBackWhole()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();

        foreach (var (offset, length) in new[] { (0, 200_000), (200_000, 100_000) })
        {
            var written = await server.CallAsync("fs_blob_write", new Dictionary<string, object?>
            {
                ["path"] = "/glucose/dist/font.woff2",
                ["contentBase64"] = Convert.ToBase64String(bytes, offset, length),
                ["offset"] = offset, ["overwrite"] = true, ["createDirectories"] = true
            }, AppsServer.TurnOf(AppsServer.Her));
            written["path"]!.GetValue<string>().ShouldBe("/glucose/dist/font.woff2", written.ToJsonString());
        }

        var read = new List<byte>();
        while (read.Count < bytes.Length)
        {
            var chunk = await server.CallAsync("fs_blob_read", new Dictionary<string, object?>
            {
                ["path"] = "/glucose/dist/font.woff2", ["offset"] = read.Count, ["length"] = 256 * 1024
            }, AppsServer.TurnOf(AppsServer.Her));
            read.AddRange(Convert.FromBase64String(chunk["contentBase64"]!.GetValue<string>()));
        }

        read.ShouldBe(bytes);
    }

    [Fact]
    public async Task FilesAreCopiedAndMovedWithinTheApp_AndTheActionsAreListedAsExecutable()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/src/index.html", "<h1>Hi</h1>");

        await server.CallAsync("fs_copy", new Dictionary<string, object?>
        {
            ["sourcePath"] = "/glucose/src", ["destinationPath"] = "/glucose/dist"
        }, AppsServer.TurnOf(AppsServer.Her));
        await server.CallAsync("fs_move", new Dictionary<string, object?>
        {
            ["sourcePath"] = "/glucose/src/index.html", ["destinationPath"] = "/glucose/src/old.html"
        }, AppsServer.TurnOf(AppsServer.Her));
        var glob = await server.CallAsync("fs_glob", new Dictionary<string, object?> { ["pattern"] = "**" },
            AppsServer.TurnOf(AppsServer.Her));

        glob["entries"]!.AsArray().Select(e => e!.GetValue<string>()).ShouldBe(
        [
            "/glucose/", "/glucose/app.json", "/glucose/check", "/glucose/diff", "/glucose/dist/", "/glucose/dist/index.html", "/glucose/history",
            "/glucose/publish", "/glucose/restore", "/glucose/rollback", "/glucose/src/", "/glucose/src/old.html", "/glucose/update"
        ]);
        glob["executables"]!.AsArray().Select(e => e!.GetValue<string>())
            .ShouldBe(["/glucose/check", "/glucose/diff", "/glucose/history", "/glucose/publish", "/glucose/restore", "/glucose/rollback", "/glucose/update"], ignoreOrder: true);
        var opened = await server.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = "/glucose/publish" },
            AppsServer.TurnOf(AppsServer.Her));
        opened["errorCode"]!.GetValue<string>().ShouldNotBeNull();
        opened["hint"]!.GetValue<string>().ShouldContain("./publish");
    }

    // The id, not the slug, names the repository and ends the hostname, so a renamed app keeps it.
    [Fact]
    public async Task MovingAnAppsDirectory_RenamesTheApp_AndKeepsItsId()
    {
        await using var server = await AppsServer.StartAsync();
        var id = Id(await server.AppAsync(AppsServer.Her, "glucose"));

        var moved = await server.CallAsync("fs_move", new Dictionary<string, object?>
        {
            ["sourcePath"] = "/glucose", ["destinationPath"] = "/sugar-today"
        }, AppsServer.TurnOf(AppsServer.Her));

        moved["message"]!.GetValue<string>().ShouldContain($"https://sugar-today-{id}.apps.test/");
        (await server.GlobAsync(AppsServer.Her, "*")).ShouldBe(["/sugar-today/"]);
    }

    // A manifest is checked on every way in: bytes streamed onto it would skip the check.
    [Fact]
    public async Task TheManifest_IsNeverWrittenAsBytes()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");

        var refused = await server.CallAsync("fs_blob_write", new Dictionary<string, object?>
        {
            ["path"] = "/glucose/app.json", ["contentBase64"] = Convert.ToBase64String("{}"u8.ToArray()),
            ["offset"] = 0, ["overwrite"] = true, ["createDirectories"] = true
        }, AppsServer.TurnOf(AppsServer.Her));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        (await server.ReadAsync(AppsServer.Her, "/glucose/app.json")).ShouldContain("Glucose today");
    }

    [Fact]
    public async Task RemovingTheDirectory_DeletesTheRepositoryAndItsMetadata()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Hi</h1>");

        var removed = await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose" },
            AppsServer.TurnOf(AppsServer.Her));

        removed["status"]!.GetValue<string>().ShouldBe("deleted", removed.ToJsonString());
        (await server.GlobAsync(AppsServer.Her, "**")).ShouldBeEmpty();
        server.StoredDirectories(AppsServer.Her).ShouldBeEmpty();
    }

    // The household's turn is held while both deletes wait for it, so each has already found the app it is asked to
    // delete.
    [Fact]
    public async Task AnAppDeletedTwiceAtOnce_IsNotThereForTheSecond()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        var turn = new TaskCompletionSource();
        var held = server.Store.OneAtATimeAsync(AppsServer.Her.TenantId, async () =>
        {
            await turn.Task;
            return true;
        }, CancellationToken.None);

        var deletes = Enumerable.Range(0, 2)
            .Select(_ => server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose" }, AppsServer.TurnOf(AppsServer.Her)))
            .ToList();
        await Eventually.Until(() => server.Spaces.Reads == 2, "both deletes to have found the app");
        turn.SetResult();
        await held;
        var answers = await Task.WhenAll(deletes);

        var refused = answers.Single(answer => answer["status"] is null);
        answers.Single(answer => answer["status"] is not null)["status"]!.GetValue<string>().ShouldBe("deleted");
        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound, refused.ToJsonString());
        refused.ToJsonString().ShouldNotContain(server.Settings.StoragePath);
    }

    // An app the household shares as an app space is not its author's alone to delete: refused, naming the
    // space an owner removes first, and nothing of it goes. Once unshared it deletes as any other.
    [Fact]
    public async Task AnAppThatIsAnAppSpace_IsNotDeleted_AndTheRefusalNamesTheSpace()
    {
        await using var server = await AppsServer.StartAsync();
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "glucose"));
        server.Spaces.Share(AppsServer.Her.TenantId, id, "Our glucose");

        var refused = await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose" },
            AppsServer.TurnOf(AppsServer.Her));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied, refused.ToJsonString());
        refused["message"]!.GetValue<string>().ShouldContain("Our glucose");
        (await server.GlobAsync(AppsServer.Her, "*")).ShouldContain("/glucose/");
        server.Spaces.Unshare(AppsServer.Her.TenantId);
        (await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose" },
            AppsServer.TurnOf(AppsServer.Her)))["status"]!.GetValue<string>().ShouldBe("deleted");
    }

    // Whether it is shared cannot be told just now: nothing is deleted, and the agent hears to try again.
    [Fact]
    public async Task AnAppWhoseSpacesCannotBeRead_IsNotDeleted()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        server.Spaces.Down = true;

        var refused = await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose" },
            AppsServer.TurnOf(AppsServer.Her));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.TransientDependency, refused.ToJsonString());
        server.StoredDirectories(AppsServer.Her).ShouldNotBeEmpty();
    }

    // The accounts service refuses this server the household's spaces: whether the app is shared is not
    // known, so nothing is deleted, and the refusal is closed as a page's would be — never a fault to retry.
    [Fact]
    public async Task AnAppWhoseSpacesAreRefused_IsNotDeleted_AndTheRefusalIsNoFaultToRetry()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        server.Spaces.Refuses = true;

        var refused = await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose" },
            AppsServer.TurnOf(AppsServer.Her));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied, refused.ToJsonString());
        refused["retryable"]!.GetValue<bool>().ShouldBeFalse();
        server.StoredDirectories(AppsServer.Her).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task TheAppsPerHousehold_AreLimited_AndTheRefusalNamesTheLimit()
    {
        await using var server = await AppsServer.StartAsync(s => s with { Quotas = s.Quotas with { AppsPerHousehold = 1 } });
        await server.AppAsync(AppsServer.Her, "glucose");

        var refused = await server.CreateAsync(AppsServer.Him, "/lights/app.json", AppsServer.Manifest("Lights"));

        refused["message"]!.GetValue<string>().ShouldContain("apps per household is 1");
    }

    [Fact]
    public async Task TheBytesPerRepository_AreLimited_AndTheRefusalNamesTheLimit()
    {
        await using var server = await AppsServer.StartAsync(s => s with { Quotas = s.Quotas with { BytesPerRepository = 64 * 1024 } });
        await server.AppAsync(AppsServer.Her, "glucose");

        var refused = await server.CreateAsync(AppsServer.Her, "/glucose/big.js", new string('x', 100 * 1024));

        refused["message"]!.GetValue<string>().ShouldContain("bytes per repository is 65536");
        (await server.GlobAsync(AppsServer.Her, "glucose/big.js")).ShouldBeEmpty();
    }

    // An owner's limit of the app's own replaces the deployment's for that app alone, above it or below.
    [Fact]
    public async Task AnAppsOwnStorageLimit_ReplacesTheDeployments_ForThatAppAlone()
    {
        await using var server = await AppsServer.StartAsync(s => s with { Quotas = s.Quotas with { BytesPerRepository = 64 * 1024 } });
        var glucose = Id(await server.AppAsync(AppsServer.Her, "glucose"));
        await server.AppAsync(AppsServer.Her, "carbs", "Carbs");
        server.Storage.Set(AppsServer.Her.TenantId, new AppStorageSection { Apps = new Dictionary<string, int> { [glucose] = 1 } });

        var kept = await server.CreateAsync(AppsServer.Her, "/glucose/big.js", new string('x', 100 * 1024));
        var past = await server.CreateAsync(AppsServer.Her, "/glucose/bigger.js", new string('x', 1024 * 1024));
        var other = await server.CreateAsync(AppsServer.Her, "/carbs/big.js", new string('x', 100 * 1024));

        kept["status"]!.GetValue<string>().ShouldBe("created");
        past["message"]!.GetValue<string>().ShouldContain("bytes per repository is 1048576");
        past["hint"]!.GetValue<string>().ShouldContain("once the app is published, ask an owner");
        other["message"]!.GetValue<string>().ShouldContain("bytes per repository is 65536");
    }

    [Fact]
    public async Task AnAppsOwnStorageLimit_MayBeLowerThanTheDeployments()
    {
        await using var server = await AppsServer.StartAsync();
        var glucose = Id(await server.AppAsync(AppsServer.Her, "glucose"));
        server.Storage.Set(AppsServer.Her.TenantId, new AppStorageSection { Apps = new Dictionary<string, int> { [glucose] = 0 } });

        var refused = await server.CreateAsync(AppsServer.Her, "/glucose/small.js", "export {};");

        refused["message"]!.GetValue<string>().ShouldContain("bytes per repository is 0");
    }

    // The deployment's limit stands in while the household's limits cannot be read, so editing never stops on
    // an outage; an app kept past it waits for them again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableStorageLimits_MeetTheDeployments(bool refused)
    {
        await using var server = await AppsServer.StartAsync(s => s with { Quotas = s.Quotas with { BytesPerRepository = 64 * 1024 } });
        var glucose = Id(await server.AppAsync(AppsServer.Her, "glucose"));
        server.Storage.Set(AppsServer.Her.TenantId, new AppStorageSection { Apps = new Dictionary<string, int> { [glucose] = 1 } });
        server.Storage.Down = !refused;
        server.Storage.Refuses = refused;

        var small = await server.CreateAsync(AppsServer.Her, "/glucose/small.js", "export {};");
        var big = await server.CreateAsync(AppsServer.Her, "/glucose/big.js", new string('x', 100 * 1024));

        small["status"]!.GetValue<string>().ShouldBe("created");
        big["message"]!.GetValue<string>().ShouldContain("bytes per repository is 65536");
    }

    // A copy that replaces what is there makes the app no larger than the copy is over it, a file or a directory's
    // files over their own names; one that brings a name of its own is weighed whole.
    [Theory]
    [InlineData("/glucose/one/x.bin", "/glucose/two/x.bin", true)]
    [InlineData("/glucose/one", "/glucose/two", true)]
    [InlineData("/glucose/one", "/glucose/three", false)]
    [InlineData("/glucose/one/x.bin", "/glucose/two/y.bin", false)]
    public async Task ACopyOverWhatIsThere_IsJudgedWithWhatItReplacesTakenOff(string source, string destination, bool fits)
    {
        await using var server = await AppsServer.StartAsync(s => s with { Quotas = s.Quotas with { BytesPerRepository = 512 * 1024 } });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/one/x.bin", new string('1', 180 * 1024));
        await server.CreateAsync(AppsServer.Her, "/glucose/two/x.bin", new string('2', 180 * 1024));

        var answer = await server.CallAsync("fs_copy", new Dictionary<string, object?>
        {
            ["sourcePath"] = source, ["destinationPath"] = destination, ["overwrite"] = true
        }, AppsServer.TurnOf(AppsServer.Her));

        if (fits)
        {
            answer["status"]!.GetValue<string>().ShouldBe("copied", answer.ToJsonString());
            (await server.ReadAsync(AppsServer.Her, "/glucose/two/x.bin")).ShouldContain("111");
        }
        else
        {
            answer["message"]!.GetValue<string>().ShouldContain("bytes per repository is 524288");
        }
    }

    // By the size it has reached less what it replaces, asked of every part: the one that is too much leaves what was there.
    [Theory]
    [InlineData(400, true)]
    [InlineData(600, false)]
    public async Task AFileSentOverOneThere_IsJudgedWithWhatItReplacesTakenOff(int kilobytes, bool fits)
    {
        await using var server = await AppsServer.StartAsync(s => s with { Quotas = s.Quotas with { BytesPerRepository = 512 * 1024 } });
        await server.AppAsync(AppsServer.Her, "glucose");
        var mount = server.MountFor(AppsServer.Her);
        await mount.WriteChunksAsync("/glucose/photo.jpg", Kilobytes(300), true, true, CancellationToken.None);

        var sent = mount.WriteChunksAsync("/glucose/photo.jpg", Kilobytes(kilobytes), true, true, CancellationToken.None);

        if (!fits)
        {
            (await Should.ThrowAsync<FileSystemOperationException>(sent)).Error.Message.ShouldContain("bytes per repository is 524288");
        }

        await Task.WhenAny(sent);
        (await mount.InfoAsync("/glucose/photo.jpg", CancellationToken.None)).ShouldBeOk().Value.Size.ShouldBe((fits ? kilobytes : 300) * 1024L);
    }

    private static IAsyncEnumerable<ReadOnlyMemory<byte>> Kilobytes(int count) =>
        Enumerable.Repeat(new ReadOnlyMemory<byte>(new byte[100 * 1024]), count / 100).ToAsyncEnumerable();

    // The server keeps names of its own for a file on its way, and no text is written under one either.
    [Fact]
    public async Task ANameTheServerKeepsForItself_IsNoFileOfAnApp()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");

        var refused = await server.CreateAsync(AppsServer.Her, $"/glucose/{ArrivingFiles.Name}-x", "text");

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument, refused.ToJsonString());
        refused.ToJsonString().ShouldNotContain(server.Settings.StoragePath);
    }

    // A file copied in is a call for each part of it, and an accounts service that takes its time to fail would
    // cost each part that time again. Once it has been away a while it is asked again.
    [Fact]
    public async Task AFileCopiedInWhileTheStorageLimitsCannotBeRead_AsksForThemOnce()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var server = await AppsServer.StartAsync(
            services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await server.AppAsync(AppsServer.Her, "glucose");
        server.Storage.Down = true;

        foreach (var offset in new[] { 0, 3, 6 })
        {
            (await WriteBytesAsync(server, "/glucose/dist/font.woff2", offset, overwrite: true))["totalBytes"]!.GetValue<int>().ShouldBe(offset + 3);
        }

        server.Storage.Reads.ShouldBe(1);
        clock.Advance(TimeSpan.FromMinutes(1));
        await WriteBytesAsync(server, "/glucose/dist/font.woff2", 9, overwrite: true);
        server.Storage.Reads.ShouldBe(2);
    }

    // Where an app's files are on the server's volume, under its household's id, is nobody's to read.
    [Fact]
    public async Task ARefusalOverAFile_NamesItAsTheCallerDid()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await WriteBytesAsync(server, "/glucose/dist/font.woff2", 0, overwrite: false);

        var again = await WriteBytesAsync(server, "/glucose/dist/font.woff2", 0, overwrite: false);
        var apart = await WriteBytesAsync(server, "/glucose/dist/font.woff2", 9, overwrite: false);
        var read = await server.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = "/glucose/dist/font.woff2" },
            AppsServer.TurnOf(AppsServer.Her));

        again["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.AlreadyExists, again.ToJsonString());
        again["message"]!.GetValue<string>().ShouldBe("File already exists: /glucose/dist/font.woff2");
        apart["message"]!.GetValue<string>().ShouldStartWith("offset 9 does not continue /glucose/dist/font.woff2 (");
        read["message"]!.GetValue<string>().ShouldContain("/glucose/dist/font.woff2");
        read["message"]!.GetValue<string>().ShouldNotContain(server.Settings.StoragePath);
    }

    private static Task<JsonNode> WriteBytesAsync(AppsServer server, string path, int offset, bool overwrite) =>
        server.CallAsync("fs_blob_write", new Dictionary<string, object?>
        {
            ["path"] = path, ["contentBase64"] = Convert.ToBase64String([0, 1, 2]), ["offset"] = offset, ["overwrite"] = overwrite
        }, AppsServer.TurnOf(AppsServer.Her));

    private static string Id(string note) => Regex.Match(note, @"\(id ([a-z0-9]{6})\)").Groups[1].Value;
}