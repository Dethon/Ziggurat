using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools.Web.Vfs;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A file a page hands over was told and thrown away, since the browser had nowhere a tool could read
// one from: it is kept in the conversation's /web.
[Collection(PlaywrightCollections.IsolatedSessionsE)]
public class PageDownloadTests(IsolatedSessionBrowserFixture fixture) : IAsyncLifetime
{
    private const string Site = "https://page-downloads.test";
    private const string Export = "id,total\n1,20\n";

    private const string Page =
        """
        <!doctype html><html><body>
        <a href="/export">Export orders</a>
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
        new Uri(route.Request.Url).AbsolutePath == "/export"
            ? route.FulfillAsync(new RouteFulfillOptions
            {
                ContentType = "text/csv",
                Headers = new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=\"orders.csv\"" },
                Body = Export
            })
            : route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = Page });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AFileThePageHandsOver_IsKeptInTheConversationsFiles_AndToldByItsPathThere()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var (browser, area, snapshot) = await OpenAsync(maxAreaBytes: 1024 * 1024);

        var exported = await browser.ActionAsync(new WebActionRequest(_sessionId, RefOf(snapshot, "Export orders")));

        exported.Status.ShouldBe(WebActionStatus.Success, exported.ErrorMessage);
        var file = exported.Downloads.ShouldHaveSingleItem();
        file.Path.ShouldBe("/web/orders.csv");
        file.Bytes.ShouldBe(Export.Length);
        file.NotKept.ShouldBeNull();
        (await File.ReadAllTextAsync(area.Resolve("/web/orders.csv").ShouldNotBeNull())).ShouldBe(Export);

        // A second one of the name is kept beside the first, never over it.
        var again = await browser.ActionAsync(new WebActionRequest(_sessionId, RefOf(snapshot, "Export orders")));
        again.Downloads.ShouldHaveSingleItem().Path.ShouldBe("/web/orders-2.csv");
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AFileThatWouldNotFit_IsNotKept_AndTheAnswerSaysWhy()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var (browser, area, snapshot) = await OpenAsync(maxAreaBytes: 5);

        var exported = await browser.ActionAsync(new WebActionRequest(_sessionId, RefOf(snapshot, "Export orders")));

        exported.Status.ShouldBe(WebActionStatus.Success, exported.ErrorMessage);
        var file = exported.Downloads.ShouldHaveSingleItem();
        file.Filename.ShouldBe("orders.csv");
        file.Path.ShouldBeNull();
        file.NotKept.ShouldNotBeNull().ShouldContain("fit");
        Directory.EnumerateFileSystemEntries(area.Directory).ShouldBeEmpty();
    }

    // An address that is a file was a dead end for a browse: the file is kept, and the answer says where.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ABrowseOfAnAddressThatIsAFile_KeepsTheFile()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var (browser, area, _) = await OpenAsync(maxAreaBytes: 1024 * 1024);

        var browsed = await browser.NavigateAsync(
            new BrowseRequest(_sessionId, $"{Site}/export") { Caller = JudgmentCaller.None });

        browsed.Status.ShouldBe(BrowseStatus.Error);
        browsed.Failure.ShouldBe(BrowseFailure.NotAPage);
        browsed.Downloads.ShouldHaveSingleItem().Path.ShouldBe("/web/orders.csv");
        (await File.ReadAllTextAsync(area.Resolve("/web/orders.csv").ShouldNotBeNull())).ShouldBe(Export);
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