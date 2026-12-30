using McpServerApps.Store;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Two conversations of one person at one published app.
public abstract class AppsWorkingCopiesBase : IAsyncLifetime
{
    private protected AppsServer _server = null!;
    private protected AppsConversation _one = null!;
    private protected AppsConversation _other = null!;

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

    private protected async Task<BuiltApp> AppAsync() =>
        (await _server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).ShouldHaveSingleItem();

    private protected async Task<string> ServedAsync() => (await AppAsync()).PublishedCommit![..7];
}