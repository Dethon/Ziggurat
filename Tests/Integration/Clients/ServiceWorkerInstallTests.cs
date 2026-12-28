using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// What an installed app downloads when the deployment moves on under it: each client's own published worker,
// installed by a real browser from a host whose files a test changes.
public sealed class ServiceWorkerInstallTests
{
    private const string Page = "index.html";
    private const string Style = "css/app.css";
    private const string Library = "_framework/library.abc123.wasm";
    private const string Icon = "icon.png";

    // Every deploy downloaded the whole app again, six megabytes for a file of a few kilobytes changed: a
    // minute of a slow line, taken from the chat it was opened for.
    [Theory]
    [InlineData("WebChat.Client")]
    [InlineData("Dashboard.Client")]
    public async Task ADeploy_DownloadsOnlyWhatItChanged_AndTheAppIsWholeWithoutTheNetwork(string client)
    {
        await using var host = await Host.StartAsync(client);
        host.Deploy("one", (Page, "a page"), (Style, "old style"), (Library, "a library"), (Icon, "an icon"));
        await using var browser = await SharedChromium.LeaseAsync();
        var page = await InstalledAsync(browser, host);

        host.Deploy("two", (Page, "a page"), (Style, "new style"), (Library, "a library"), (Icon, "an icon"));
        (await UpdatedAsync(page)).ShouldBeTrue();

        host.Asked.ShouldBe([Style]);
        (await HeldAsync(page)).ShouldBe(
            ["a page", "new style", "a library", "an icon"], "what the worker answers with the network gone");
    }

    // On a line that drops, an install that failed on its last file began again from its first.
    [Theory]
    [InlineData("WebChat.Client")]
    [InlineData("Dashboard.Client")]
    public async Task AnInstallThatFailed_GoesOnFromWhereItGot(string client)
    {
        await using var host = await Host.StartAsync(client);
        host.Deploy("one", (Page, "a page"), (Style, "old style"), (Library, "a library"), (Icon, "an icon"));
        await using var browser = await SharedChromium.LeaseAsync();
        var page = await InstalledAsync(browser, host);

        host.Deploy("two", (Page, "a page"), (Style, "new style"), (Library, "a library"), (Icon, "a new icon"));
        host.Failing = Icon;
        (await UpdatedAsync(page)).ShouldBeFalse();
        (await HeldAsync(page)).ShouldBe(
            ["a page", "old style", "a library", "an icon"], "the app as it was, until the new one is whole");

        host.Failing = null;
        host.Forget();
        (await UpdatedAsync(page)).ShouldBeTrue();

        host.Asked.ShouldBe([Icon]);
        (await HeldAsync(page)).ShouldBe(["a page", "new style", "a library", "a new icon"]);
    }

    private static async Task<IPage> InstalledAsync(SharedChromium.Lease browser, Host host)
    {
        var page = await browser.NewPageAsync();
        await page.GotoAsync(host.Origin + "/blank");
        await page.EvaluateAsync(
            """
            async () => {
              const controlled = new Promise(done => navigator.serviceWorker.addEventListener('controllerchange', done, { once: true }));
              await navigator.serviceWorker.register('/service-worker.js');
              await controlled;
            }
            """);
        host.Forget();
        return page;
    }

    // As the browser looks for a new worker by itself. Whether the one it found came to be the page's.
    private static Task<bool> UpdatedAsync(IPage page) => page.EvaluateAsync<bool>(
        """
        async () => {
          const registration = await navigator.serviceWorker.getRegistration();
          await registration.update();
          const found = registration.installing ?? registration.waiting ?? registration.active;
          return await new Promise(done => {
            const settled = () => ['activated', 'redundant'].includes(found.state) && done(found.state === 'activated');
            found.addEventListener('statechange', settled);
            settled();
          });
        }
        """);

    private static Task<string[]> HeldAsync(IPage page) => page.EvaluateAsync<string[]>(
        """
        async paths => {
          const held = [];
          for (const path of paths) {
            const kept = await caches.match(new URL(path, location.origin).href);
            held.push(kept ? await kept.text() : 'nothing');
          }
          return held;
        }
        """, new[] { Page, Style, Library, Icon });

    private sealed class Host(WebApplication app) : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _asked = new();
        private volatile Dictionary<string, string> _files = [];
        private volatile string _manifest = "";

        public string Origin { get; private set; } = "";
        public string? Failing { get; set; }
        public IReadOnlyList<string> Asked => [.. _asked.Order()];

        public void Forget() => _asked.Clear();

        public void Deploy(string version, params (string Path, string Content)[] files)
        {
            _files = files.ToDictionary(file => file.Path, file => file.Content);
            _manifest = "self.assetsManifest = " + JsonSerializer.Serialize(new
            {
                version,
                assets = files.Select(file => new
                {
                    url = file.Path,
                    hash = "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(file.Content)))
                })
            });
        }

        public static async Task<Host> StartAsync(string client)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var host = new Host(app);
            var worker = await File.ReadAllTextAsync(Path.Combine(
                TestHelpers.FindSolutionRoot(), client, "wwwroot", "service-worker.published.js"));
            app.MapGet("/{**path}", (string path, HttpContext http) =>
            {
                http.Response.Headers.CacheControl = "no-cache";
                return path switch
                {
                    "blank" => Results.Text("<!DOCTYPE html>", "text/html"),
                    "service-worker.js" => Results.Text(worker, "text/javascript"),
                    "push-handler.js" => Results.Text("", "text/javascript"),
                    "service-worker-assets.js" => Results.Text(host._manifest, "text/javascript"),
                    _ => host.Serve(path)
                };
            });
            await app.StartAsync();
            host.Origin = app.Urls.Single().Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
            return host;
        }

        private IResult Serve(string path)
        {
            _asked.Enqueue(path);
            return path == Failing ? Results.StatusCode(StatusCodes.Status502BadGateway)
                : _files.TryGetValue(path, out var content) ? Results.Text(content, "text/plain")
                : Results.NotFound();
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}