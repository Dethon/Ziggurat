using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Apps;
using Domain.Tools;
using McpServerApps.Background;
using McpServerApps.Calls;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

// A built app's preview in its own headless Chromium, as the person whose turn ran `./check`, at each viewport
// asked; what it saw goes to `/<slug>/.checks/latest/`. The page reaches only its origin, the CDNs and its
// manifest's `connect` origins; anything else is aborted and reported. Contracts: apps.md, "Checks".
//   AppChecks.cs             the run: slot, deadline, browser, report
//   AppChecks.Viewport.cs    one viewport's page and the icon
//   AppChecks.ViewportRun.cs what one viewport saw
//   AppChecks.Assertions.cs  the app's assertion files, run in the page
//   AppChecks.Parallel.cs    or each in a page of its own, several at once
//   CheckSlots.cs            the concurrency limits
//   CheckRuns.cs             each check's own folder, swept and published
//   CheckPasses.cs           how each assertion file last came out, and on which of the app's code (AppCode.cs)
public sealed partial class AppChecks(
    AppsSettings settings, AppSessions sessions, PageCalls calls, BuiltAppStore store, WorkingCopies copies, BackgroundChecks background,
    CheckDriver driver,
    TimeProvider clock, ILogger<AppChecks> logger)
{
    public const string LatestDirectory = "latest";
    public const string ReportFile = "report.json";

    public static readonly IReadOnlyList<int> IconSizes = [512, 64];

    public static string IconFile(int size) => $"icon-{size}.png";

    public static readonly IReadOnlyList<CheckViewport> DefaultViewports = [new(390, 844), new(1280, 800)];

    private const int MaxEntries = 200;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CheckSlots _slots = new(settings, clock);
    private readonly CheckRuns _runs = new();
    private readonly CheckPasses _passes = new();

    internal int Running => _slots.Running;

    internal int Waiting => _slots.Waiting;

    // Held to what a real page could have saved; null where the app's tree says nothing.
    public async Task<(string? Json, ToolErrorResult? Problem)> SettingsAsync(WorkingFiles files, string path, CancellationToken ct)
    {
        var limit = settings.ViewerSettings.MaxBytes;
        return await files.Repository.TreeFileAsync(path, limit + 1, ct) is not { } file ? (null, null)
            : KeptJson.Of(file, limit) is { } json ? (json, null)
            : (null, AppViewerSettings.Takes(limit));
    }

    // The request's assertions that have not passed as they are, at its route, on each of its viewports
    // (CheckPasses): what `--failed` runs.
    public Task<IReadOnlyList<CheckAssertion>> NotPassedAsync(WorkingFiles files, CheckRequest request, CancellationToken ct) =>
        _passes.NotPassedAsync(files, request, ct);

    // How the app's assertion files stand on that code (CheckPasses): what a publish says of what it serves.
    public Task<CheckStanding> StandingAsync(
        WorkingFiles files, IReadOnlyList<CheckAssertion> assertions, string? settings, AppCode code, CancellationToken ct) =>
        _passes.StandingAsync(files, assertions, settings, code, ct);

    // What was seen of a conversation's files, once a publish has made them the shared ones.
    public async Task HandOverAsync(WorkingFiles published, WorkingFiles shared, CancellationToken ct)
    {
        _runs.HandOver(published, shared);
        await _passes.HandOverAsync(published, shared, ct);
    }

    // From the ask, a slot wait included: the call's token has the deadline's length left and no more.
    public async Task<CheckOutcome> RunAsync(BuiltApp app, WorkingFiles files, CheckRequest request, CancellationToken ct)
    {
        var asked = new Asked(clock.GetUtcNow(), clock.GetTimestamp());
        if (await _slots.AdmitAsync(app.HouseholdId, Remaining(asked), ct) is { } refused)
        {
            return refused;
        }

        try
        {
            if (store.IsRemoved(app.Id))
            {
                return new CheckOutcome.Gone();
            }

            // A file that passed while the page's calls were refused has not passed as a suite runs it.
            var kept = request is { Refuse.Count: 0, Assertions.Count: > 0 };
            var before = kept ? await CodeAsync(app, files, ct) : null;
            var report = await CheckAsync(app, files, request, asked, ct);
            if (kept)
            {
                var checkedFiles = await SeenNowAsync(app, files);
                var after = await CodeAsync(app, checkedFiles, CancellationToken.None);
                await _passes.RecordAsync(
                    checkedFiles, request, report, before?.Fingerprint == after?.Fingerprint ? before : null, CancellationToken.None);
            }

            return new CheckOutcome.Ran(report);
        }
        finally
        {
            _slots.Release(app.HouseholdId);
        }
    }

    // Where the files a check began on are now: published under it, they are the shared ones, and what it saw is theirs.
    private Task<WorkingFiles> SeenNowAsync(BuiltApp app, WorkingFiles files) =>
        copies.SeenAsync(app, files.Copy?.Name, CancellationToken.None);

    // What the preview serves now, or none where git could not read it whole: a file written or deleted under it. The
    // check stands without it.
    private async Task<AppCode?> CodeAsync(BuiltApp app, WorkingFiles files, CancellationToken ct)
    {
        try
        {
            return AppCode.Of(await files.Repository.TreeFilesAsync(ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
                                   && ex is InvalidOperationException or IOException or OperationCanceledException)
        {
            logger.LogWarning(ex, "What a check of app {AppId} ran on could not be read", app.Id);
            return null;
        }
    }

    // The wall clock for what the report and session say, the passing one for every span (apps.md, "Checks").
    private readonly record struct Asked(DateTimeOffset At, long Timestamp);

    private Task<IBrowser> OpenBrowserAsync(CheckBrowserSettings browser, BrowserTypeLaunchOptions options, CancellationToken ct) =>
        driver.OpenAsync(playwright => CheckBrowser.OpenAsync(playwright, browser, options), ct);

    private TimeSpan Remaining(Asked asked) =>
        settings.Checks.Deadline - clock.GetElapsedTime(asked.Timestamp) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    // On the report's one timeline: a start or a finish never comes before the ask.
    private DateTimeOffset Now(Asked asked) => asked.At + clock.GetElapsedTime(asked.Timestamp);

    private async Task<CheckReport> CheckAsync(BuiltApp app, WorkingFiles files, CheckRequest request, Asked asked, CancellationToken ct)
    {
        var started = Now(asked);
        var limits = settings.Checks;
        var deadlineAt = asked.At + limits.Deadline;
        var origin = AppOrigin.PreviewOf(app.Id, files.Copy?.Name);
        var host = origin.HostOf(app.Slug, settings.AppsDomain);
        var address = $"http://{host}";
        using var lease = _runs.Begin(store.Shared(app).ChecksDirectory);
        var run = lease.Path;
        var record = new CheckRecord(request.Settings, request.Refuse);
        string openSession(CheckRecord kept) => sessions.OpenCheck(
            app.Author, origin, request.CallToken, request.Household, deadlineAt, kept);
        var session = openSession(record);
        var preview = new Preview(address + request.Path,
            new HashSet<string>([address, .. settings.Cdns, .. request.Manifest.Connect], StringComparer.OrdinalIgnoreCase));
        using var deadline = new CancellationTokenSource(Remaining(asked), clock);
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // Beside the viewports, not after: each may take most of the check.
        var script = background.RunAsync(app, files, request, stopped.Token);
        var viewports = new List<ViewportRun>();
        var iconShown = false;
        string? failure = null;
        try
        {
            await using var browser = await OpenBrowserAsync(limits.Browser, CheckBrowser.Options(settings, address), stopped.Token);
            await using var closing = stopped.Token.Register(() => _ = browser.CloseAsync());
            foreach (var viewport in request.Viewports)
            {
                var seen = new ViewportRun(viewport, record.Begin(), preview.Origin);
                viewports.Add(seen);
                if (request.Parallel is null)
                {
                    await ViewAsync(browser, seen, preview, session, request.Assertions, run, stopped.Token);
                    continue;
                }

                seen.Apart = new ViewportRun?[request.Assertions.Count];
                await ViewAsync(browser, seen, preview, session, [], run, stopped.Token);
                await AssertApartAsync(browser, seen, preview, request, openSession, stopped.Token);
            }

            await ShowIconAsync(browser, AppIcon.Svg(request.Manifest, IconDrawing(files, request.Manifest)), run, stopped.Token);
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
                _runs.Discard(lease);
            }
        }

        // A call still being answered as its page closed (a worker's write) is reported once answered, until the deadline.
        try
        {
            await record.SettledAsync().WaitAsync(stopped.Token);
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
            Parallel = request.Parallel,
            Refused = request.Refuse.Count == 0 ? null : request.Refuse,
            DeadlineHit = deadline.IsCancellationRequested,
            Unopened = [.. request.Viewports.Skip(viewports.Count).Select(v => v.Name)],
            IconShown = iconShown,
            Error = failure,
            Viewports = [.. viewports.Select(v => v.Report())],
            Background = await script
        };
        await File.WriteAllTextAsync(Path.Combine(run, ReportFile), JsonSerializer.Serialize(report, _json), CancellationToken.None);
        _runs.Publish((await SeenNowAsync(app, files)).ChecksDirectory, lease);
        return report;
    }

    private static string OriginOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetLeftPart(UriPartial.Authority)
            : "";

    // Its path as the server reads it, or null for an address elsewhere.
    private static string? PathOn(string url, string origin) =>
        string.Equals(OriginOf(url), origin, StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(new Uri(url).AbsolutePath) : null;
}