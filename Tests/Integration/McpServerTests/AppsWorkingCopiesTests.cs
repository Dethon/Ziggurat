using Domain.DTOs.Channel;
using McpServerApps.Store;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Each conversation changes a published app at the same path, on files of its own, and publishes its own work alone.
public sealed class AppsWorkingCopiesTests : AppsWorkingCopiesBase
{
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
            ? global::Domain.Apps.AppOrigin.PreviewOf(id, null).HostOf("glucose", AppsServer.AppsDomain)
            : _server.PreviewOf("glucose", id, of.Turn);
        var page = await _server.GetAsync(host, "/", _server.SessionFor(AppsServer.Her, host));
        return await page.Content.ReadAsStringAsync();
    }
}