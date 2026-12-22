using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools.Web.Vfs;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// No file could be given to a page at all. One is now, where it is the conversation's own: copied to
// /web by whoever means the page to have it.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class PageUploadTests(IsolatedSessionBrowserFixture fixture) : IAsyncLifetime
{
    private const string Site = "https://page-uploads.test";

    private const string Page =
        """
        <!doctype html><html><body>
        <label>Your CV <input type="file" id="cv"></label>
        <button id="attach">Attach a photo</button>
        <button>Said so</button>
        <input type="file" id="photo" hidden multiple>
        <p id="said"></p>
        <script>
          const said = document.getElementById('said');
          const tell = e => said.textContent = 'Picked ' + [...e.target.files].map(f => f.name + ' of ' + f.size).join(' and ');
          document.getElementById('cv').addEventListener('change', tell);
          document.getElementById('photo').addEventListener('change', tell);
          document.getElementById('attach').addEventListener('click', () => document.getElementById('photo').click());
        </script>
        </body></html>
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"web-files-{Guid.NewGuid():N}");
    private readonly string _sessionId = $"jonas:{Guid.NewGuid():N}";
    private PlaywrightWebBrowser? _browser;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Task ServeAsync(IRoute route) =>
        route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = Page });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AFileOfTheConversations_IsGivenToTheFieldThatAsksForOne()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var (browser, area, snapshot) = await OpenAsync(maxAreaBytes: 1024 * 1024);
        await File.WriteAllTextAsync(Path.Combine(area.Directory, "cv.txt"), "hello");

        var given = await browser.ActionAsync(
            new WebActionRequest(_sessionId, RefOf(snapshot, "Your CV"), WebActionType.Upload, "/web/cv.txt"));

        given.Status.ShouldBe(WebActionStatus.Success, given.ErrorMessage);
        given.Snapshot.ShouldNotBeNull().ShouldContain("Picked cv.txt of 5");
    }

    // Most sites hide the field and show a button of their own, which opens the chooser.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AButtonThatOpensAChooser_IsGivenTheFiles()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var (browser, area, snapshot) = await OpenAsync(maxAreaBytes: 1024 * 1024);
        await File.WriteAllTextAsync(Path.Combine(area.Directory, "front.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(area.Directory, "back.txt"), "three");

        var given = await browser.ActionAsync(new WebActionRequest(
            _sessionId, RefOf(snapshot, "Attach a photo"), WebActionType.Upload, "/web/front.txt\n/web/back.txt"));

        given.Status.ShouldBe(WebActionStatus.Success, given.ErrorMessage);
        given.Snapshot.ShouldNotBeNull().ShouldContain("Picked front.txt of 3 and back.txt of 5");
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WhatIsNotAFileOfTheConversations_IsRefused_AndThePageIsNotTouched()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var (browser, area, snapshot) = await OpenAsync(maxAreaBytes: 1024 * 1024);

        var refused = await browser.ActionAsync(
            new WebActionRequest(_sessionId, RefOf(snapshot, "Your CV"), WebActionType.Upload, "/vault/cv.pdf"));

        refused.Status.ShouldBe(WebActionStatus.InvalidRequest);
        refused.ErrorMessage.ShouldNotBeNull().ShouldContain("/vault/cv.pdf");
        refused.ErrorMessage.ShouldContain("/web");

        // A button that opens no chooser is no place for a file, and says so rather than timing out unexplained.
        await File.WriteAllTextAsync(Path.Combine(area.Directory, "cv.txt"), "hello");
        var nowhere = await browser.ActionAsync(
            new WebActionRequest(_sessionId, RefOf(snapshot, "Said so"), WebActionType.Upload, "/web/cv.txt"));
        nowhere.Status.ShouldBe(WebActionStatus.InvalidRequest);
        nowhere.ErrorMessage.ShouldNotBeNull().ShouldContain("asked for no file");

        // One file is all a field takes unless it says otherwise.
        var tooMany = await browser.ActionAsync(new WebActionRequest(
            _sessionId, RefOf(snapshot, "Your CV"), WebActionType.Upload, "/web/cv.txt\n/web/cv.txt"));
        tooMany.Status.ShouldBe(WebActionStatus.InvalidRequest);
        tooMany.ErrorMessage.ShouldNotBeNull().ShouldContain("one file");
    }

    private async Task<(PlaywrightWebBrowser Browser, WebFileArea Area, string Snapshot)> OpenAsync(long maxAreaBytes)
    {
        var areas = new WebFileAreas(_root, maxAreaBytes);
        _browser = new PlaywrightWebBrowser(browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint!), files: areas);
        await _browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var nav = await _browser.NavigateAsync(new BrowseRequest(_sessionId, $"{Site}/") { Caller = JudgmentCaller.None });
        nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
        var snapshot = await _browser.SnapshotAsync(new SnapshotRequest(_sessionId));
        return (_browser, areas.For(_sessionId), snapshot.Snapshot.ShouldNotBeNull());
    }
}