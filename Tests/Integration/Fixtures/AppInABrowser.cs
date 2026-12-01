using System.Collections.Concurrent;
using McpServerApps.Serving;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Integration.Fixtures;

// Her built app opened in real Chromium, signed in, once its service worker is ready. `browser` runs in the page
// before anything else does, and may list what it saw as `steps`.
public sealed class AppInABrowser : IAsyncDisposable
{
    private readonly ConcurrentQueue<string> _violations = new();
    private IPlaywright _playwright = null!;
    private IBrowser _browser = null!;

    public required AppsServer Server { get; init; }
    public required string Origin { get; init; }
    public IPage Page { get; private set; } = null!;
    public IReadOnlyList<string> Violations => [.. _violations];

    public static async Task<AppInABrowser> AtAsync(AppsServer server, string host, string? browser = null)
    {
        var app = new AppInABrowser { Server = server, Origin = $"http://{host}:{server.Settings.Listeners.Pages}" };
        app._playwright = await Playwright.CreateAsync();
        app._browser = await app._playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false"
        });
        var context = await app._browser.NewContextAsync();
        app.Page = await context.NewPageAsync();
        app.Page.Console += (_, message) =>
        {
            if (message.Text.Contains("Content Security Policy", StringComparison.Ordinal))
            {
                app._violations.Enqueue(message.Text);
            }
        };
        if (browser is not null)
        {
            await app.Page.AddInitScriptAsync(browser);
        }

        var cdp = await context.NewCDPSessionAsync(app.Page);
        var set = await cdp.SendAsync("Network.setCookie", new Dictionary<string, object>
        {
            ["name"] = AppSessions.CookieName, ["value"] = server.SessionFor(AppsServer.Her, host), ["url"] = app.Origin + "/",
            ["path"] = "/", ["secure"] = true, ["httpOnly"] = true, ["sameSite"] = "Lax"
        });
        set!.Value.GetProperty("success").GetBoolean().ShouldBeTrue();
        await app.Page.GotoAsync(app.Origin + "/");
        await app.Page.EvaluateAsync("async () => { await navigator.serviceWorker.ready; }");
        return app;
    }

    public Task<string[]> StepsAsync() => Page.EvaluateAsync<string[]>("steps");

    public async Task<string> ErrorsAsync()
    {
        var read = await Server.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = "/freezer/errors" },
            AppsServer.TurnOf(AppsServer.Her));
        return read["content"]?.GetValue<string>() ?? "";
    }

    public async ValueTask DisposeAsync()
    {
        await _browser.DisposeAsync();
        _playwright.Dispose();
        await Server.DisposeAsync();
    }
}