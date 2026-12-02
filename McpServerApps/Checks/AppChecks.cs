using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Apps;
using Domain.Contracts;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Background;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

// A check: a built app's preview opened in a headless Chromium of its own (CheckBrowser: launched here,
// or in the deployment on the browser server in the `apps-browser` container), as the person whose turn
// ran `./check`, at each viewport asked, and what it saw written where the mount shows it
// (`/<slug>/.checks/latest/`): one screenshot per viewport and a report of the console, failed requests,
// content-policy violations, the writes the page made (each mocked or refused by the agent, never made), an
// accessibility snapshot and the app's own assertion files' outcomes.
//
// - **What was written is this server's word, never the page's**: the writes and asks' writes are those it
//   forwarded and answered on the check's session (CheckWrites), and an assertion reads them there, handed
//   `apps.writes()` by the run that holds it (AssertAsync), which the page has no name for.
//
// - **It reads as the person whose turn ran it**: an app session this server opens itself for the
//   preview (AppSessions.OpenCheck), its reads carrying the call's own token to the agent, ended with the
//   check.
// - **Nothing of the app runs outside the page.** Assertion files are read here as text and evaluated
//   in the page, where the app's own code runs; the page reaches only its origin, the CDNs and its
//   manifest's `connect` origins — anything else, a navigation onto the deployment's network included, is
//   aborted and reported.
// - **Its background script runs twice beside it** (BackgroundChecks), once a check and not once a viewport.
// - **A check past a limit waits for a slot**, inside its own deadline, which runs from when it was
//   asked; one past its deadline is stopped and says so.
public sealed class AppChecks(
    AppsSettings settings, AppSessions sessions, BuiltAppStore store, BackgroundChecks background, CheckDriver driver,
    TimeProvider clock, ILogger<AppChecks> logger)
{
    public const string LatestDirectory = "latest";
    public const string ReportFile = "report.json";

    // The home screen icon as it installs, at full size and at launcher size.
    public static readonly IReadOnlyList<int> IconSizes = [512, 64];

    public static string IconFile(int size) => $"icon-{size}.png";

    // A phone and a desktop, when a check names none.
    public static readonly IReadOnlyList<CheckViewport> DefaultViewports = [new(390, 844), new(1280, 800)];

    private const int MaxEntries = 200;

    // The member of an assertion's `apps` that reads the viewport's writes.
    public const string WritesMember = "writes";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _byHousehold = new(StringComparer.Ordinal);
    private int _running;

    // Checks waiting for a slot, each woken to look again whenever one is let go.
    private readonly List<TaskCompletionSource> _waiting = [];

    // How many checks are running now, every household's.
    internal int Running
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    // How many checks are waiting for a slot now.
    internal int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count;
            }
        }
    }

    // What the app says a check's page and script start with of a viewer's settings (null where it says nothing),
    // held to what a real page could have saved.
    public async Task<(string? Json, ToolErrorResult? Problem)> SettingsAsync(BuiltApp app, string path, CancellationToken ct)
    {
        var limit = settings.ViewerSettings.MaxBytes;
        return await store.Repository(app).TreeFileAsync(path, limit + 1, ct) is not { } file ? (null, null)
            : KeptJson.Of(file, limit) is { } json ? (json, null)
            : (null, AppViewerSettings.Takes(limit));
    }

    // The deadline runs from the ask, a wait for a slot included: the page reads on the call's token,
    // which has the deadline's length left when it arrives and no more.
    public async Task<CheckOutcome> RunAsync(BuiltApp app, CheckRequest request, CancellationToken ct)
    {
        var asked = new Asked(clock.GetUtcNow(), clock.GetTimestamp());
        if (await AdmitAsync(app.HouseholdId, asked, ct) is { } refused)
        {
            return refused;
        }

        try
        {
            return new CheckOutcome.Ran(await CheckAsync(app, request, asked, ct));
        }
        finally
        {
            Release(app.HouseholdId);
        }
    }

    // Waits for a slot until the deadline, then is refused naming the limit that kept it out.
    private async Task<CheckOutcome.Refused?> AdmitAsync(string household, Asked asked, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(Remaining(asked), clock);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        while (true)
        {
            TaskCompletionSource woken;
            CheckOutcome.Refused full;
            lock (_gate)
            {
                if (TryTake(household) is not { } kept)
                {
                    return null;
                }

                full = kept;
                woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Add(woken);
            }

            try
            {
                await woken.Task.WaitAsync(waiting.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return full;
            }
            finally
            {
                lock (_gate)
                {
                    _waiting.Remove(woken);
                }
            }
        }
    }

    // Under the gate: takes a slot, or names the limit that is full.
    private CheckOutcome.Refused? TryTake(string household)
    {
        var limits = settings.Checks;
        var mine = _byHousehold.GetValueOrDefault(household);
        if (mine >= limits.PerHousehold)
        {
            return new CheckOutcome.Refused("concurrent checks per household", limits.PerHousehold);
        }

        if (_running >= limits.Total)
        {
            return new CheckOutcome.Refused("concurrent checks on this server", limits.Total);
        }

        _byHousehold[household] = mine + 1;
        _running++;
        return null;
    }

    private void Release(string household)
    {
        lock (_gate)
        {
            _running--;
            if (--_byHousehold[household] == 0)
            {
                _byHousehold.Remove(household);
            }

            _waiting.ForEach(waiter => waiter.TrySetResult());
        }
    }

    // When a check was asked, on the wall clock for what its report and session say and on the passing one for
    // every span: a wall clock set back or forward (WSL resyncs one by a second or more) said a check that waited
    // had not, and stopped one that waited across a step forward the moment it started.
    private readonly record struct Asked(DateTimeOffset At, long Timestamp);

    // Through the one driver every check shares. A browser that could not be had may be the driver's doing (its
    // process ended, its connection closed), so it is started again and asked once more; what fails then is the
    // browser's, and the check says so.
    private async Task<IBrowser> OpenBrowserAsync(CheckBrowserSettings browser, BrowserTypeLaunchOptions options, CancellationToken ct)
    {
        var playwright = await driver.GetAsync(ct);
        try
        {
            return await CheckBrowser.OpenAsync(playwright, browser, options);
        }
        catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException && !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "A check's browser could not be had through its driver; the driver is started again");
            await driver.LostAsync(playwright);
            return await CheckBrowser.OpenAsync(await driver.GetAsync(ct), browser, options);
        }
    }

    private TimeSpan Remaining(Asked asked) =>
        settings.Checks.Deadline - clock.GetElapsedTime(asked.Timestamp) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    // Now, on the report's one timeline, as far past the ask as has passed: a start or a finish never comes before it.
    private DateTimeOffset Now(Asked asked) => asked.At + clock.GetElapsedTime(asked.Timestamp);

    private async Task<CheckReport> CheckAsync(BuiltApp app, CheckRequest request, Asked asked, CancellationToken ct)
    {
        var started = Now(asked);
        var limits = settings.Checks;
        var deadlineAt = asked.At + limits.Deadline;
        var host = $"{app.Slug}-{app.Id}{AppOrigin.PreviewSuffix}.{settings.AppsDomain}";
        var address = $"http://{host}";
        var checks = store.ChecksDirectory(app);
        Sweep(checks);
        var run = Path.Combine(checks, $"run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(run);
        var writes = new CheckWrites(request.Settings);
        var session = sessions.OpenCheck(
            app.Author, new AppOrigin(app.Id, Preview: true), request.CallToken, request.Household, deadlineAt, writes);
        var reachable = new HashSet<string>([address, .. settings.Cdns, .. request.Manifest.Connect], StringComparer.OrdinalIgnoreCase);
        using var deadline = new CancellationTokenSource(Remaining(asked), clock);
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // Beside the viewports, since each may take most of the check; it ends with the check.
        var script = background.RunAsync(app, request, stopped.Token);
        var viewports = new List<ViewportRun>();
        var iconShown = false;
        string? failure = null;
        try
        {
            await using var browser = await OpenBrowserAsync(limits.Browser, CheckBrowser.Options(settings, address), stopped.Token);
            await using var closing = stopped.Token.Register(() => _ = browser.CloseAsync());
            foreach (var viewport in request.Viewports)
            {
                var seen = new ViewportRun(viewport, writes.Begin());
                viewports.Add(seen);
                await ViewAsync(browser, seen, address + request.Path, session, reachable, request.Assertions, run, stopped.Token);
            }

            await ShowIconAsync(browser, AppIcon.Svg(request.Manifest, IconDrawing(app, request.Manifest)), run, stopped.Token);
            iconShown = true;
        }
        catch (Exception ex) when (stopped.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogInformation(ex, "A check of app {AppId} was stopped at its deadline of {Deadline}", app.Id, limits.Deadline);
        }
        catch (PlaywrightException ex)
        {
            logger.LogWarning(ex, "A check of app {AppId} could not run its browser", app.Id);
            failure = $"the browser could not run the check: {ex.Message}";
        }
        finally
        {
            sessions.End(session);
            await script;
            if (ct.IsCancellationRequested)
            {
                Directory.Delete(run, recursive: true);
            }
        }

        // A write still being answered when its page closed (a worker's) is the report's once answered; past the
        // deadline nothing more is waited for.
        try
        {
            await writes.SettledAsync().WaitAsync(stopped.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        var report = new CheckReport
        {
            App = app.Slug,
            Origin = $"https://{host}",
            Path = request.Path,
            AskedAt = asked.At,
            StartedAt = started,
            FinishedAt = Now(asked),
            Deadline = limits.Deadline,
            DeadlineHit = deadline.IsCancellationRequested,
            Unopened = [.. request.Viewports.Skip(viewports.Count).Select(v => v.Name)],
            IconShown = iconShown,
            Error = failure,
            Viewports = [.. viewports.Select(v => v.Report())],
            Background = await script
        };
        await File.WriteAllTextAsync(Path.Combine(run, ReportFile), JsonSerializer.Serialize(report, _json), CancellationToken.None);
        Publish(checks, run);
        return report;
    }

    // One viewport in a context of its own: the session's cookie, the page opened and let settle, then
    // shown, read for structure, and asked its assertions — each only while the page is still the
    // preview. The route sees a navigation's first request alone, so an origin the app may reach can
    // redirect the browser anywhere; what was captured of anything but the preview is dropped, never kept.
    private async Task ViewAsync(
        IBrowser browser, ViewportRun seen, string url, string session, IReadOnlySet<string> reachable,
        IReadOnlyList<CheckAssertion> assertions, string run, CancellationToken stopped)
    {
        var viewport = seen.Viewport;
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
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
        var preview = OriginOf(url);
        await context.AddInitScriptAsync(ViolationListener);
        var page = await context.NewPageAsync();
        bool onPreview() => string.Equals(OriginOf(page.Url), preview, StringComparison.OrdinalIgnoreCase);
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
                seen.Console.Enqueue(new ConsoleEntry("uncaught", error, null));
            }
        };
        page.RequestFailed += (_, failed) => seen.Failed.Enqueue(new FailedRequest(failed.Method, failed.Url, null,
            failed.Failure is { } why && why.Contains("ERR_BLOCKED_BY_CLIENT", StringComparison.Ordinal)
                ? "blocked: a check's page reaches only its own origin, the CDNs and its manifest's connect origins"
                : failed.Failure));
        page.Response += (_, response) =>
        {
            // A POST alone: a navigation there is answered with the app's own index, which is no write.
            if (response.Request.Method == HttpMethods.Post && IsRecorded(response.Url, preview))
            {
                seen.Answers.Enqueue(WrittenAsync(response, seen));
            }
            else if (response.Status == StatusCodes.Status422UnprocessableEntity && IsOn(response.Url, preview, $"{AppCalls.OriginPath}/"))
            {
                seen.EnvelopeUrls.Enqueue(response.Url);
                seen.Refusals.Enqueue(RefusedAsync(response));
            }
            else if (response.Status >= 400 && IsOn(response.Url, preview, AppAsks.OriginPath))
            {
                seen.FailedAsks.Enqueue(FailedAskAsync(response, seen));
            }
            else if (response.Status >= 400)
            {
                seen.Failed.Enqueue(new FailedRequest(response.Request.Method, response.Url, response.Status, null));
            }
        };

        // The browser's own protocol, on one session: the writes the page sends are seen there as it sends them, ahead
        // of an assertion's ask made after them, since AssertAsync runs there too (Playwright's request events, behind
        // its routing, often come after it).
        var cdp = await context.NewCDPSessionAsync(page);
        cdp.Event("Network.requestWillBeSent").OnEvent += (_, sent) =>
        {
            if (sent?.GetProperty("request") is { } request && request.GetProperty("method").GetString() == HttpMethods.Post
                && request.GetProperty("url").GetString() is { } at && IsRecorded(at, preview))
            {
                seen.Sent(sent.Value.GetProperty("requestId").GetString()!);
            }
        };
        foreach (var ended in new[] { "Network.responseReceived", "Network.loadingFailed" })
        {
            cdp.Event(ended).OnEvent += (_, answered) => seen.Answered(answered?.GetProperty("requestId").GetString());
        }

        // A document replaced (a reload, a link followed) takes what it sent with it, never answered here; the new one's
        // writes are sent after this, on the same session.
        cdp.Event("Page.frameNavigated").OnEvent += (_, navigated) =>
        {
            if (navigated is { } document && !document.GetProperty("frame").TryGetProperty("parentId", out JsonElement _))
            {
                seen.Replaced();
            }
        };

        await cdp.SendAsync("Network.enable");
        await cdp.SendAsync("Page.enable");

        // Host-only and Secure, as the app sign-in sets it: through the browser's own protocol, since
        // Playwright's cookie call makes a domain cookie, which a `__Host-` name refuses.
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

        var shot = Path.Combine(run, viewport.Screenshot);
        if (onPreview())
        {
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = shot, Timeout = 0 });
            var accessibility = await page.Locator("body").AriaSnapshotAsync(new LocatorAriaSnapshotOptions { Timeout = 0 });
            if (onPreview())
            {
                seen.Screenshot = viewport.Screenshot;
                seen.Accessibility = accessibility;
            }
            else
            {
                File.Delete(shot);
            }
        }

        foreach (var assertion in assertions.TakeWhile(_ => onPreview()))
        {
            var outcome = await AssertAsync(cdp, seen, assertion, stopped);
            seen.Assertions.Add(onPreview() ? outcome : outcome with { Passed = false, Message = LeftThePreview });
        }

        // Where the assertions left the page (a story read to its end), which the first screenshot,
        // taken as it loaded, cannot show.
        if (seen.Assertions.Count > 0 && onPreview())
        {
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(run, viewport.ScreenshotAfter), Timeout = 0 });
            if (onPreview())
            {
                seen.ScreenshotAfter = viewport.ScreenshotAfter;
            }
            else
            {
                File.Delete(Path.Combine(run, viewport.ScreenshotAfter));
            }
        }

        if (!onPreview())
        {
            seen.Error = $"{LeftThePreview}; nothing it showed after that is kept";
        }

        await Task.WhenAll(seen.Refusals);
        await Task.WhenAll(seen.FailedAsks);
        await Task.WhenAll(seen.Answers);
        seen.Finished = true;
    }

    // The icon the preview would install with, drawn by the check's own browser from the server's own SVG
    // (the badge included) as a picture in a page of nothing else: what a launcher shows, at each size.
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
            await page.Locator($"#icon-{size}").ScreenshotAsync(new LocatorScreenshotOptions
            {
                Path = Path.Combine(run, IconFile(size)), OmitBackground = true, Timeout = 0
            });
        }
    }

    // The drawing the working tree's manifest names, as the preview serves it: a file under its root, no link.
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

    // A read of the household (POST /_vfs/<operation>) or an ask (POST /_ask) the preview's library made, on
    // the preview itself.
    private static bool IsOn(string url, string preview, string path) =>
        string.Equals(OriginOf(url), preview, StringComparison.OrdinalIgnoreCase)
        && new Uri(url).AbsolutePath.StartsWith(path, StringComparison.Ordinal);

    // What this server keeps on the check's own record as it answers it (CheckWrites): a write, or a word about
    // notifications.
    private static bool IsRecorded(string url, string preview) =>
        IsOn(url, preview, $"{AppNotifications.OriginPath}/")
        || (IsOn(url, preview, $"{AppCalls.OriginPath}/") && WriteOperation(url) is not null);

    // The write a /_vfs/<operation> on the preview is, or null for a read.
    private static string? WriteOperation(string url) =>
        new Uri(url).AbsolutePath[(AppCalls.OriginPath.Length + 1)..] is var operation && AppCalls.Operations.IsWrite(operation)
            ? operation
            : null;

    // A write's answer as the page was given it, read for what it says of the page alone (what was written is the
    // server's, CheckWrites): under 400 nothing, so its body is never waited for — a page need not read it. Refused
    // with the tools' envelope, which the page may well have handled, its console line is dropped; anything else 400
    // or worse (no session's 404, nobody answering) is a failed request.
    private static async Task WrittenAsync(IResponse response, ViewportRun seen)
    {
        if (response.Status < 400)
        {
            return;
        }

        if (CheckWrites.IsRefusal(response.Status, await AnswerAsync(response)))
        {
            seen.EnvelopeUrls.Enqueue(response.Url);
        }
        else
        {
            seen.Failed.Enqueue(new FailedRequest(response.Request.Method, response.Url, response.Status, null));
        }
    }

    // An ask answered with the tools' envelope is the page's to handle, as a refused read is: what it asked, why
    // it failed, and on the preview what fixes it (the reply that was no JSON, the agent's own words for a turn
    // it failed). Anything else answered there (no session's 404) stays a failed request.
    private static async Task<FailedAsk?> FailedAskAsync(IResponse response, ViewportRun seen)
    {
        if (await AnswerAsync(response) is { } answer && ReadFailedAsk(response.Status, response.Request.PostData, answer) is { } failed)
        {
            seen.EnvelopeUrls.Enqueue(response.Url);
            return failed;
        }

        seen.Failed.Enqueue(new FailedRequest(response.Request.Method, response.Url, response.Status, null));
        return null;
    }

    // Null where the answer is no envelope: a body that is no JSON (the origin's 404 page), or one whose fields
    // are not the envelope's types (FromEnvelope reads them as strings). An envelope naming no code is still
    // the ask failing, as the tools' taxonomy reads one: internal_error.
    internal static FailedAsk? ReadFailedAsk(int status, string? asked, string answer)
    {
        try
        {
            var body = JsonNode.Parse(answer);
            return ToolErrorResult.FromEnvelope(body) is { } failed
                ? new FailedAsk(status, AskedText(asked), failed.ErrorCode, failed.Message, failed.Hint,
                    TextAt(body, AppAsks.ReplyField), TextAt(body, AppAsks.FailureField))
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? TextAt(JsonNode? body, string name) =>
        body?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // Null for a page that went away before the answer was read (Playwright throws): a failed request.
    private static async Task<string?> AnswerAsync(IResponse response)
    {
        try
        {
            return await response.TextAsync();
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private const int MaxAskedText = 200;

    // The ask's text as its wire names it (AppAskRequest, read with JSON's web names).
    private static readonly string _askedTextField = JsonNamingPolicy.CamelCase.ConvertName(nameof(AppAskRequest.Text));

    // What the page asked, when it asked in JSON (an ask with images is a form, its text left unsaid), clipped.
    private static string? AskedText(string? body)
    {
        try
        {
            using var read = JsonDocument.Parse(body ?? "");
            return ClippedAsk(Text(read.RootElement, _askedTextField));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // An ask's text as the report shows it.
    internal static string? ClippedAsk(string? text) => text is { Length: > MaxAskedText } ? $"{text[..MaxAskedText]}…" : text;

    // What a refused read asked (its operation, and the path its arguments name) and why it was refused,
    // off the tools' envelope; a page gone before the body was read leaves the why unsaid.
    private static async Task<RefusedRead> RefusedAsync(IResponse response)
    {
        var operation = new Uri(response.Url).AbsolutePath[(AppCalls.OriginPath.Length + 1)..];
        var path = PathOf(response.Request.PostData);
        try
        {
            using var envelope = JsonDocument.Parse(await response.TextAsync());
            return new RefusedRead(operation, path, Text(envelope.RootElement, "errorCode"), Text(envelope.RootElement, "message"));
        }
        catch (Exception ex) when (ex is PlaywrightException or JsonException)
        {
            return new RefusedRead(operation, path, null, null);
        }
    }

    private static readonly string[] _pathArguments = ["filePath", "basePath", "path", "directoryPath"];

    private static string? PathOf(string? arguments)
    {
        try
        {
            using var read = JsonDocument.Parse(arguments ?? "");
            return _pathArguments.Select(name => Text(read.RootElement, name)).FirstOrDefault(path => path is not null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // An assertion file is the body of an async function run in the page: it passes when it returns (what it returns
    // is its message) and fails with what it throws. One that does not parse fails with why; one cut short by the
    // deadline is no outcome at all. Its `apps` is the page's own with `writes` laid over it (WritesMember): a call
    // the run makes the browser's protocol answer, here, with the viewport's writes as the report lists them, once
    // every write the page sent before asking is kept (ViewportRun.WritesAsync). The run is held by its handle alone,
    // never by a name the page could replace, define first or shadow.
    private static async Task<AssertionOutcome> AssertAsync(ICDPSession cdp, ViewportRun seen, CheckAssertion assertion, CancellationToken stopped)
    {
        try
        {
            var made = (await cdp.SendAsync("Runtime.evaluate", new Dictionary<string, object>
            {
                ["expression"] = AssertionRun(assertion.Source), ["userGesture"] = true
            }))!.Value;
            if (Thrown(made) is { } unmade)
            {
                return new AssertionOutcome(assertion.File, false, unmade);
            }

            var run = made.GetProperty("result").GetProperty("objectId").GetString()!;
            while (true)
            {
                var next = (await CallAsync(cdp, run, "function () { return this.next(); }", null)).GetProperty("result").GetProperty("value");
                if (!next.TryGetProperty("asked", out _))
                {
                    return new AssertionOutcome(assertion.File, next.GetProperty("passed").GetBoolean(), next.GetProperty("message").GetString() ?? "");
                }

                await CallAsync(cdp, run, "function (listed) { this.deliver(listed); }",
                    JsonSerializer.SerializeToElement(await seen.WritesAsync(stopped), _json));
            }
        }
        catch (PlaywrightException ex) when (!stopped.IsCancellationRequested)
        {
            return new AssertionOutcome(assertion.File, false, ex.Message);
        }
    }

    // A function of the assertion's run, called on it and awaited, its answer by value.
    private static async Task<JsonElement> CallAsync(ICDPSession cdp, string run, string function, JsonElement? argument)
    {
        var called = (await cdp.SendAsync("Runtime.callFunctionOn", new Dictionary<string, object>
        {
            ["objectId"] = run, ["functionDeclaration"] = function, ["awaitPromise"] = true, ["returnByValue"] = true, ["userGesture"] = true,
            ["arguments"] = argument is { } value ? new object[] { new Dictionary<string, object> { ["value"] = value } } : Array.Empty<object>()
        }))!.Value;
        return Thrown(called) is { } thrown ? throw new PlaywrightException(thrown) : called;
    }

    // What an evaluation threw, as the page described it.
    private static string? Thrown(JsonElement evaluated) =>
        evaluated.TryGetProperty("exceptionDetails", out var details)
            ? details.TryGetProperty("exception", out var exception) && exception.TryGetProperty("description", out var description)
                ? description.GetString()
                : details.GetProperty("text").GetString()
            : null;

    // The run of one assertion: started as it is made, asked `next()` until it has an outcome, each `writes()` it
    // awaits answering `{ asked: true }` until `deliver` hands every one waiting what was written so far.
    private static string AssertionRun(string source) =>
        $$"""
          (() => {
            const asked = [];
            let look = () => {};
            const writes = () => new Promise(resolve => {
              asked.push(resolve);
              look();
            });
            const apps = Object.freeze({ ...globalThis.apps, {{WritesMember}}: writes });
            let outcome;
            (async () => {
              try {
                const value = await (async () => {
          {{source}}
                })();
                return { passed: true, message: value === undefined || value === null ? '' : String(value) };
              } catch (error) {
                return { passed: false, message: error instanceof Error ? error.message : String(error) };
              }
            })().then(settled => {
              outcome = settled;
              look();
            });
            return {
              next: () => new Promise(resolve => {
                look = () => asked.length > 0 ? resolve({ asked: true }) : outcome && resolve(outcome);
                look();
              }),
              deliver: listed => asked.splice(0).forEach(resolve => resolve(listed))
            };
          })()
          """;

    // What an earlier check left half done (a crash, a server stopped mid-check). A household runs one
    // check at a time, so nothing else is writing here.
    private static void Sweep(string checks)
    {
        if (!Directory.Exists(checks))
        {
            return;
        }

        foreach (var stale in Directory.EnumerateDirectories(checks)
                     .Where(d => Path.GetFileName(d) is var name && (name.StartsWith("run-") || name.StartsWith("retired-"))))
        {
            Directory.Delete(stale, recursive: true);
        }
    }

    // The finished run becomes what the mount shows, whole: the last run's files never mix with this one's.
    private static void Publish(string checks, string run)
    {
        var latest = Path.Combine(checks, LatestDirectory);
        var retired = Path.Combine(checks, $"retired-{Guid.NewGuid():N}");
        if (Directory.Exists(latest))
        {
            Directory.Move(latest, retired);
        }

        Directory.Move(run, latest);
        if (Directory.Exists(retired))
        {
            Directory.Delete(retired, recursive: true);
        }
    }

    private static string OriginOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetLeftPart(UriPartial.Authority)
            : "";

    private const string LeftThePreview = "the page left the preview for an origin the check does not show";

    private const string ViolationBinding = "__zigguratCheckPolicyViolation";

    // Every content-policy refusal the document meets, handed to the check as it happens.
    private const string ViolationListener =
        $$"""
          document.addEventListener('securitypolicyviolation', e => globalThis.{{ViolationBinding}}(JSON.stringify({
            directive: e.effectiveDirective, blockedUri: e.blockedURI || null,
            sourceFile: e.sourceFile || null, line: e.lineNumber || null, sample: e.sample || null
          })));
          """;

    // What one viewport saw, gathered from the page's events as they come.
    private sealed class ViewportRun(CheckViewport viewport, CheckWrites.ViewportWrites written)
    {
        public CheckViewport Viewport => viewport;
        public ConcurrentQueue<ConsoleEntry> Console { get; } = new();
        public ConcurrentQueue<FailedRequest> Failed { get; } = new();
        public ConcurrentQueue<PolicyViolation> Violations { get; } = new();
        public ConcurrentQueue<Task<RefusedRead>> Refusals { get; } = new();
        public ConcurrentQueue<Task<FailedAsk?>> FailedAsks { get; } = new();
        // Each write answer the page was given, read for what it says of the page (a refusal's console line, a failed
        // request), never for what was written.
        public ConcurrentQueue<Task> Answers { get; } = new();

        // The writes the page sent that it has no answer to yet, by the browser's request id.
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _sent = new(StringComparer.Ordinal);

        public void Sent(string request) =>
            _sent.TryAdd(request, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Answered(string? request)
        {
            if (request is not null && _sent.TryRemove(request, out var sent))
            {
                sent.TrySetResult();
            }
        }

        // A new document: the old one's writes are no longer waited on; what reached the server is kept all the same.
        public void Replaced()
        {
            foreach (var request in _sent.Keys)
            {
                Answered(request);
            }
        }

        // What the viewport wrote, once every write the page has sent is answered — and so kept, since the server keeps
        // a write before answering it — and every write the server is answering (a worker's) is kept; a write sent
        // after this is asked is not waited for.
        public async Task<ListedWrites> WritesAsync(CancellationToken stopped)
        {
            await Task.WhenAll(_sent.Values.Select(sent => sent.Task)).WaitAsync(stopped);
            await written.AnsweredAsync().WaitAsync(stopped);
            return written.Listed(MaxEntries);
        }

        // The addresses answered with the tools' envelope: a refused read's, a failed ask's, a refused write's.
        public ConcurrentQueue<string> EnvelopeUrls { get; } = new();
        public List<AssertionOutcome> Assertions { get; } = [];
        public string? Screenshot { get; set; }
        public string? ScreenshotAfter { get; set; }
        public string? Accessibility { get; set; }
        public bool Settled { get; set; }
        public bool Finished { get; set; }
        public string? Error { get; set; }

        // Chromium logs every answer of 400 or worse as an error, at the address asked ("<url>:0:0"); for a
        // refused read or write or a failed ask the page may well have handled, that line says nothing the entry does not.
        private bool IsRefusalsOwn(ConsoleEntry entry) =>
            entry is { Type: "error", Location: { } at }
            && EnvelopeUrls.Any(url => at.StartsWith(url + ":", StringComparison.Ordinal));

        public ViewportReport Report()
        {
            var listed = written.Listed(MaxEntries);
            return new ViewportReport
            {
                Name = viewport.Name,
                Width = viewport.Width,
                Height = viewport.Height,
                Screenshot = Screenshot,
                ScreenshotAfter = ScreenshotAfter,
                Settled = Settled,
                Finished = Finished,
                Error = Error,
                Console = [.. Console.Where(entry => !IsRefusalsOwn(entry)).Take(MaxEntries)],
                FailedRequests = [.. Failed.Take(MaxEntries)],
                PolicyViolations = [.. Violations.Take(MaxEntries)],
                RefusedReads = [.. Refusals.Where(refusal => refusal.IsCompletedSuccessfully).Select(refusal => refusal.Result).Take(MaxEntries)],
                FailedAsks =
                [
                    .. FailedAsks.Where(ask => ask.IsCompletedSuccessfully).Select(ask => ask.Result).OfType<FailedAsk>().Take(MaxEntries)
                ],
                Writes = listed.Writes,
                AskWrites = listed.AskWrites,
                Notifications = listed.Notifications,
                Accessibility = Accessibility,
                Assertions = [.. Assertions]
            };
        }
    }
}

public sealed record CheckViewport(int Width, int Height)
{
    public string Name => $"{Width}x{Height}";
    public string Screenshot => $"{Name}.png";
    public string ScreenshotAfter => $"{Name}-after.png";
}

// One assertion file of the app's `checks/`, by its path in the app, and its text.
public sealed record CheckAssertion(string File, string Source);

// What to check: the route opened, at each viewport, the manifest it is served under, the app's assertion
// files, and the token of the call that asked, which the page reads and asks with, and the household that
// call proved, which its asks' cap is read on.
public sealed record CheckRequest(
    IReadOnlyList<CheckViewport> Viewports, string Path, AppManifest Manifest, IReadOnlyList<CheckAssertion> Assertions,
    string CallToken, ICallHousehold Household, string? Settings = null);

public abstract record CheckOutcome
{
    public sealed record Ran(CheckReport Report) : CheckOutcome;

    public sealed record Refused(string Limit, int Value) : CheckOutcome;
}

public sealed record CheckReport
{
    public required string App { get; init; }

    // The preview's address as a person opens it, through the proxy.
    public required string Origin { get; init; }
    public required string Path { get; init; }

    // When the check was asked for; it started later when it waited for a slot.
    public required DateTimeOffset AskedAt { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
    public required TimeSpan Deadline { get; init; }

    // Stopped there: a viewport the check did not finish has only what it saw by then, or none.
    public required bool DeadlineHit { get; init; }

    // The viewports asked for that the deadline left unopened, and whether the icon was drawn.
    public IReadOnlyList<string> Unopened { get; init; } = [];
    public bool IconShown { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<ViewportReport> Viewports { get; init; }

    // Its background script's two runs; none where it has no script.
    public CheckScript? Background { get; init; }
}

public sealed record ViewportReport
{
    public required string Name { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public string? Screenshot { get; init; }

    // The page once its assertions ran, where they drove it; none where none ran.
    public string? ScreenshotAfter { get; init; }

    // Whether the network went quiet within Checks:Settle before the page was shown.
    public required bool Settled { get; init; }

    // Whether everything was asked of it before the deadline: assertions not run are missing.
    public bool Finished { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<ConsoleEntry> Console { get; init; }
    public required IReadOnlyList<FailedRequest> FailedRequests { get; init; }
    public required IReadOnlyList<PolicyViolation> PolicyViolations { get; init; }

    // Reads of the household refused with the tools' envelope: the page's to handle, so not a failure.
    public required IReadOnlyList<RefusedRead> RefusedReads { get; init; }

    // Asks answered with the tools' envelope: the page's to handle too, so not a failure either.
    public required IReadOnlyList<FailedAsk> FailedAsks { get; init; }

    // Every write the page made, in the order answered: each made nowhere (a check's writes are mocked) or
    // refused with the tools' envelope, which is the page's to handle, so neither is a failure.
    public required IReadOnlyList<AppWriteEntry> Writes { get; init; }

    // The asks whose turns wrote, each with the writes its turn made nowhere (a check's ask is mocked too), in
    // the order answered; an ask that wrote nothing is not here.
    public required IReadOnlyList<CheckAskWrites> AskWrites { get; init; }

    // What the page did about notifications, in the order answered: turned on or off and sent nowhere, or
    // refused with the tools' envelope, the page's to handle, so none is a failure.
    public required IReadOnlyList<AppNotificationEntry> Notifications { get; init; }
    public string? Accessibility { get; init; }
    public required IReadOnlyList<AssertionOutcome> Assertions { get; init; }
}

public sealed record ConsoleEntry(string Type, string Text, string? Location);

// A request that failed outright (Error) or was answered 400 or worse (Status), but for a refused read.
public sealed record FailedRequest(string Method, string Url, int? Status, string? Error);

public sealed record RefusedRead(string Operation, string? Path, string? ErrorCode, string? Message);

// An ask whose turn wrote: its status, what it asked (Text, when it was JSON), and each write its turn made
// nowhere, in the shape of the page's own (Mocked, never refused: a refused call is the model's to read).
public sealed record CheckAskWrites(int Status, string? Text, IReadOnlyList<AppWriteEntry> Writes);

// An ask answered with the tools' envelope: its status, what it asked (Text, when it was JSON), the envelope's
// code, message and hint, and on the preview the reply that was no JSON (Reply) or the agent's own words for
// a turn it failed (Failure).
public sealed record FailedAsk(
    int Status, string? Text, string ErrorCode, string? Message, string? Hint, string? Reply, string? Failure);

public sealed record PolicyViolation(string Directive, string? BlockedUri, string? SourceFile, int? Line, string? Sample);

public sealed record AssertionOutcome(string File, bool Passed, string Message);