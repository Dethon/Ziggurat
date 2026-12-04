using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Apps;
using Domain.Tools;
using McpServerApps.Background;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

// A check: a built app's preview opened in a headless Chromium of its own (CheckBrowser), as the person whose
// turn ran `./check` (an app session on the call's own token, AppSessions.OpenCheck), at each viewport asked.
// What it saw is written where the mount shows it (`/<slug>/.checks/latest/`): a screenshot per viewport and a
// report of the console, failed requests, policy violations, the writes (CheckWrites: the server's word, never
// the page's), an accessibility snapshot and the app's assertion files' outcomes. Its background script runs
// twice beside it (BackgroundChecks), once per check. Nothing of the app runs outside the page: the page
// reaches only its origin, the CDNs and its manifest's `connect` origins; anything else is aborted and reported.
//   AppChecks.cs             the run: slot, deadline, browser, report, publishing it
//   AppChecks.Viewport.cs    one viewport's page and the icon
//   AppChecks.ViewportRun.cs what one viewport saw
//   AppChecks.Answers.cs     reading the page's answered requests (writes, refused reads, failed asks)
//   AppChecks.Assertions.cs  the app's assertion files, run in the page
//   CheckSlots.cs            the concurrency limits
public sealed partial class AppChecks(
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

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CheckSlots _slots = new(settings, clock);

    internal int Running => _slots.Running;

    internal int Waiting => _slots.Waiting;

    // What the app says a check's page and script start with of a viewer's settings (null where it says nothing),
    // held to what a real page could have saved.
    public async Task<(string? Json, ToolErrorResult? Problem)> SettingsAsync(BuiltApp app, string path, CancellationToken ct)
    {
        var limit = settings.ViewerSettings.MaxBytes;
        return await store.Repository(app).TreeFileAsync(path, limit + 1, ct) is not { } file ? (null, null)
            : KeptJson.Of(file, limit) is { } json ? (json, null)
            : (null, AppViewerSettings.Takes(limit));
    }

    // The deadline runs from the ask, a wait for a slot included: the page reads on the call's token, which has
    // the deadline's length left when it arrives and no more.
    public async Task<CheckOutcome> RunAsync(BuiltApp app, CheckRequest request, CancellationToken ct)
    {
        var asked = new Asked(clock.GetUtcNow(), clock.GetTimestamp());
        if (await _slots.AdmitAsync(app.HouseholdId, Remaining(asked), ct) is { } refused)
        {
            return refused;
        }

        try
        {
            return new CheckOutcome.Ran(await CheckAsync(app, request, asked, ct));
        }
        finally
        {
            _slots.Release(app.HouseholdId);
        }
    }

    // The wall clock for what the report and session say, the passing one for every span (apps.md, "Checks").
    private readonly record struct Asked(DateTimeOffset At, long Timestamp);

    // Through the one driver every check shares (CheckDriver.OpenAsync).
    private Task<IBrowser> OpenBrowserAsync(CheckBrowserSettings browser, BrowserTypeLaunchOptions options, CancellationToken ct) =>
        driver.OpenAsync(playwright => CheckBrowser.OpenAsync(playwright, browser, options), ct);

    private TimeSpan Remaining(Asked asked) =>
        settings.Checks.Deadline - clock.GetElapsedTime(asked.Timestamp) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    // On the report's one timeline: a start or a finish never comes before the ask.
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
}