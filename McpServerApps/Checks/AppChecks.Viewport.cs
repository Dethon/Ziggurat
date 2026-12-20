using System.Text;
using System.Text.Json;
using Domain.Apps;
using McpServerApps.Serving;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

public sealed partial class AppChecks
{
    // Where a check's pages open: the address asked, and the origins they may reach.
    private sealed record Preview(string Url, IReadOnlySet<string> Reachable)
    {
        public string Origin => OriginOf(Url);
    }

    private sealed record OpenPage(IBrowserContext Context, IPage Page, ICDPSession Cdp, string Origin) : IAsyncDisposable
    {
        // The route sees a navigation's first request alone, so an origin the app may reach can redirect it anywhere.
        public bool OnPreview => Shows(Page, Origin);

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static bool Shows(IPage page, string origin) => string.Equals(OriginOf(page.Url), origin, StringComparison.OrdinalIgnoreCase);

    // The preview in a fresh context, storage empty, loaded and settled; what it does is kept on `seen`.
    private async Task<OpenPage> OpenAsync(
        IBrowser browser, ViewportRun seen, Preview preview, string session, CancellationToken stopped)
    {
        var viewport = seen.Viewport;
        var (url, reachable) = preview;
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = viewport.Width, Height = viewport.Height },
            DeviceScaleFactor = 1,
            ServiceWorkers = ServiceWorkerPolicy.Allow
        });
        await context.RouteAsync("**/*", route =>
            reachable.Contains(OriginOf(route.Request.Url)) ? route.ContinueAsync() : route.AbortAsync("blockedbyclient"));
        await context.ExposeFunctionAsync<string>(ViolationBinding, json =>
        {
            if (JsonSerializer.Deserialize<PolicyViolation>(json, _json) is { } violation)
            {
                seen.Violations.Enqueue(violation);
            }
        });
        var origin = preview.Origin;
        await context.AddInitScriptAsync(ViolationListener);
        var page = await context.NewPageAsync();
        bool onPreview() => Shows(page, origin);
        page.Console += (_, message) =>
        {
            if (onPreview())
            {
                seen.Console.Enqueue(new ConsoleEntry(message.Type, message.Text, message.Location));
            }
        };
        page.PageError += (_, error) =>
        {
            if (onPreview())
            {
                seen.Console.Enqueue(new ConsoleEntry(ConsoleEntry.Uncaught, error, null));
            }
        };
        page.RequestFailed += (_, failed) => seen.Failed.Enqueue(new FailedRequest(failed.Method, failed.Url, null,
            failed.Failure is { } why && why.Contains("ERR_BLOCKED_BY_CLIENT", StringComparison.Ordinal)
                ? "blocked: a check's page reaches only its own origin, the CDNs and its manifest's connect origins"
                : failed.Failure));
        page.Response += (_, response) =>
        {
            // A POST alone: a navigation there is answered with the app's own index, which is no write.
            if (response.Request.Method == HttpMethods.Post && IsRecorded(response.Url, origin))
            {
                seen.Answers.Enqueue(WrittenAsync(response, seen));
            }
            else if (response.Status == StatusCodes.Status422UnprocessableEntity && IsOn(response.Url, origin, $"{AppCalls.OriginPath}/"))
            {
                seen.EnvelopeUrls.Enqueue(response.Url);
                seen.Refusals.Enqueue(RefusedAsync(response));
            }
            else if (response.Status >= 400 && IsOn(response.Url, origin, AppAsks.OriginPath))
            {
                seen.FailedAsks.Enqueue(FailedAskAsync(response, seen));
            }
            else if (response.Status >= 400)
            {
                seen.Failed.Enqueue(new FailedRequest(response.Request.Method, response.Url, response.Status, null));
            }
        };

        // On CDP, the session AssertAsync runs on, so a write is seen before an assertion's ask made after it
        // (apps.md, "Checks").
        var cdp = await context.NewCDPSessionAsync(page);
        cdp.Event("Network.requestWillBeSent").OnEvent += (_, sent) =>
        {
            if (sent?.GetProperty("request") is { } request && request.GetProperty("method").GetString() == HttpMethods.Post
                && request.GetProperty("url").GetString() is { } at && IsRecorded(at, origin))
            {
                seen.Sent(sent.Value.GetProperty("requestId").GetString()!);
            }
        };
        foreach (var ended in new[] { "Network.responseReceived", "Network.loadingFailed" })
        {
            cdp.Event(ended).OnEvent += (_, answered) => seen.Answered(answered?.GetProperty("requestId").GetString());
        }

        // A replaced document's unanswered writes are never answered here.
        cdp.Event("Page.frameNavigated").OnEvent += (_, navigated) =>
        {
            if (navigated is { } document && !document.GetProperty("frame").TryGetProperty("parentId", out JsonElement _))
            {
                seen.Replaced();
            }
        };

        await cdp.SendAsync("Network.enable");
        await cdp.SendAsync("Page.enable");

        // Host-only and Secure, as the app sign-in sets it: Playwright's cookie call makes a domain cookie, which a
        // `__Host-` name refuses.
        await cdp.SendAsync("Network.setCookie", new Dictionary<string, object>
        {
            ["name"] = AppSessions.CookieName, ["value"] = session, ["url"] = url, ["path"] = "/",
            ["secure"] = true, ["httpOnly"] = true, ["sameSite"] = "Lax"
        });

        try
        {
            await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 0 });
        }
        catch (PlaywrightException ex) when (!stopped.IsCancellationRequested)
        {
            seen.Error = ex.Message;
        }

        try
        {
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions
            {
                Timeout = (float)settings.Checks.Settle.TotalMilliseconds
            });
            seen.Settled = true;
        }
        catch (TimeoutException)
        {
            seen.Settled = false;
        }

        return new OpenPage(context, page, cdp, origin);
    }

    // Captured only while the page is still the preview.
    private async Task ViewAsync(
        IBrowser browser, ViewportRun seen, Preview preview, string session, IReadOnlyList<CheckAssertion> assertions, string run,
        CancellationToken stopped)
    {
        var viewport = seen.Viewport;
        await using var opened = await OpenAsync(browser, seen, preview, session, stopped);
        var page = opened.Page;
        var shot = Path.Combine(run, viewport.Screenshot);
        if (opened.OnPreview)
        {
            await Captures.TakeAsync(() => page.ScreenshotAsync(new PageScreenshotOptions { Path = shot, Timeout = 0 }), stopped);
            var accessibility = await page.Locator("body").AriaSnapshotAsync(new LocatorAriaSnapshotOptions { Timeout = 0 });
            if (opened.OnPreview)
            {
                seen.Screenshot = viewport.Screenshot;
                seen.Accessibility = accessibility;
            }
            else
            {
                File.Delete(shot);
            }
        }

        foreach (var assertion in assertions.TakeWhile(_ => opened.OnPreview))
        {
            await AssertAsync(opened, seen, assertion, stopped);
        }

        if (seen.Assertions.Count > 0 && opened.OnPreview)
        {
            await Captures.TakeAsync(
                () => page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(run, viewport.ScreenshotAfter), Timeout = 0 }),
                stopped);
            if (opened.OnPreview)
            {
                seen.ScreenshotAfter = viewport.ScreenshotAfter;
            }
            else
            {
                File.Delete(Path.Combine(run, viewport.ScreenshotAfter));
            }
        }

        await FinishAsync(opened, seen);
    }

    private static async Task FinishAsync(OpenPage opened, ViewportRun seen)
    {
        if (!opened.OnPreview)
        {
            seen.Error = $"{LeftThePreview}; nothing it showed after that is kept";
        }

        await Task.WhenAll(seen.Refusals);
        await Task.WhenAll(seen.FailedAsks);
        await Task.WhenAll(seen.Answers);
        seen.Finished = true;
    }

    // From the server's own SVG (badge included), so it shows what installs.
    private static async Task ShowIconAsync(IBrowser browser, string svg, string run, CancellationToken stopped)
    {
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = IconSizes.Max(), Height = IconSizes.Sum() }, DeviceScaleFactor = 1
        });
        var page = await context.NewPageAsync();
        var source = $"data:image/svg+xml;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(svg))}";
        await page.SetContentAsync(
            "<body style=\"margin:0\">"
            + string.Concat(IconSizes.Select(size => $"<img id=\"icon-{size}\" src=\"{source}\" width=\"{size}\" height=\"{size}\" style=\"display:block\">"))
            + "</body>", new PageSetContentOptions { Timeout = 0 });
        await page.WaitForFunctionAsync("() => [...document.images].every(i => i.complete && i.naturalWidth > 0)", null,
            new PageWaitForFunctionOptions { Timeout = 0 }).WaitAsync(stopped);
        foreach (var size in IconSizes)
        {
            await Captures.TakeAsync(() => page.Locator($"#icon-{size}").ScreenshotAsync(new LocatorScreenshotOptions
            {
                Path = Path.Combine(run, IconFile(size)), OmitBackground = true, Timeout = 0
            }), stopped);
        }
    }

    // As the preview serves it: a file under the tree's root, never a link.
    private byte[]? IconDrawing(BuiltApp app, AppManifest manifest)
    {
        if (manifest.Icon is not { } icon)
        {
            return null;
        }

        var file = Path.Combine(store.Repository(app).WorkTree, manifest.Root, AppIcon.Relative(icon));
        return File.Exists(file) && new FileInfo(file).LinkTarget is null && new FileInfo(file).Length <= AppIcon.MaxBytes
            ? File.ReadAllBytes(file)
            : null;
    }

    private const string LeftThePreview = "the page left the preview for an origin the check does not show";

    private const string ViolationBinding = "__zigguratCheckPolicyViolation";

    private const string ViolationListener =
        $$"""
          document.addEventListener('securitypolicyviolation', e => globalThis.{{ViolationBinding}}(JSON.stringify({
            directive: e.effectiveDirective, blockedUri: e.blockedURI || null,
            sourceFile: e.sourceFile || null, line: e.lineNumber || null, sample: e.sample || null
          })));
          """;
}