using Domain.Contracts;
using Domain.Tools.Web.Vfs;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The Camoufox browser behind web_browse, web_snapshot, web_action, view_image and web_screenshot. The tab
// pool and its walls are BrowserSessionManager's; this carries pages to it and reads them.
//   PlaywrightWebBrowser.cs              fields, handoff forwarding, teardown
//   PlaywrightWebBrowser.Navigate.cs     web_browse's entry, later windows, the error envelopes
//   PlaywrightWebBrowser.BrowsePage.cs   loading one page: commit, captcha, gate, overlays, re-ask
//   PlaywrightWebBrowser.PageContent.cs  stamping images, marking frames and the read, JSON-LD
//   PlaywrightWebBrowser.Snapshot.cs     web_snapshot, numbered captures
//   PlaywrightWebBrowser.Actions.cs      web_action: its entry and what each action answers, back, popups
//   PlaywrightWebBrowser.Gestures.cs     the one run a gesture has, and waiting for what it led to
//   PlaywrightWebBrowser.ElementGestures.cs  aiming at the element a ref names, and what is done to it
//   PlaywrightWebBrowser.PageGestures.cs     aiming at a point of the screen or at the page, and what is done there
//   PlaywrightWebBrowser.Images.cs       view_image fetches, web_screenshot and its marks
//   PlaywrightWebBrowser.Contexts.cs     the anonymous and per-person contexts, their state
//   PlaywrightWebBrowser.Connection.cs   connecting, and reconnecting a dropped connection
//   PlaywrightWebBrowser.EscapeHatch.cs  what tests arrange and read pages through
// Beside it: PageArrival, which every way of getting to a page goes through, over MainFrameNavigationWatch,
// PageSettling and BotWalls, and WallPass, which gets a browse past what stands in its page's place.
public partial class PlaywrightWebBrowser(
    ICaptchaSolver? captchaSolver = null,
    string? wsEndpoint = null,
    Func<Task<IBrowser>>? browserFactory = null,
    int tabCap = BrowserSessionManager.DefaultTabCap,
    TimeSpan? idleTimeout = null,
    ModalDismisser? modalDismisser = null,
    IMetricsPublisher? metricsPublisher = null,
    IPersonStateStore? personStates = null,
    TimeSpan? workDeadline = null,
    TimeSpan? connectDeadline = null,
    TimeSpan? navigationDeadline = null,
    TimeSpan? gestureNavigationDeadline = null,
    TimeSpan? gestureDeadline = null,
    TimeSpan? gestureGrace = null,
    TimeSpan? frameDeadline = null,
    TimeSpan? wallPatience = null,
    TimeProvider? clock = null,
    string? timeZone = null,
    WebFileAreas? files = null,
    TimeSpan? downloadLimit = null,
    TimeSpan? operationTimeout = null)
    : IWebBrowser, IHandoffBrowser, IPersonContexts, IAsyncDisposable
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    // Shared by every browse not made as a person. Every context in _contexts dies with its connection.
    private IBrowserContext? _anonymous;
    private readonly List<IBrowserContext> _contexts = [];

    // A task, so two parallel first browses as one person share one context rather than racing to make two.
    private readonly Dictionary<string, Task<IBrowserContext>> _personContexts = [];
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly BrowserSessionManager _sessions = new(
        timeProvider: clock,
        idleTimeout: idleTimeout ?? TimeSpan.FromMinutes(30),
        pruneInterval: TimeSpan.FromMinutes(5),
        tabCap: tabCap,
        workDeadline: workDeadline,
        wallPatience: wallPatience,
        files: files,
        downloadLimit: downloadLimit);
    private readonly ModalDismisser _modalDismisser = modalDismisser ?? new ModalDismisser();
    private readonly IMetricsPublisher _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
    private readonly AccessibilitySnapshotService _snapshotService = new(frameDeadline);
    private bool _initialized;
    // Bumped under _initLock, so a reconnect replaces only the connection that failed, never one another
    // caller already re-established.
    private long _connectionGeneration;
    public const string DefaultTimeZone = "Europe/Madrid";

    // Playwright times navigation steps by the system clock, so a test names its own; every other wait here
    // goes by the sessions' clock.
    private readonly float _navigationTimeoutMs =
        (float)(navigationDeadline ?? TimeSpan.FromSeconds(30)).TotalMilliseconds;

    private readonly WallPass _wallPass =
        new(captchaSolver, (float)(navigationDeadline ?? TimeSpan.FromSeconds(30)).TotalMilliseconds);

    // For the page a gesture asked for, apart from a browse's own load: a test that waits this one out still has
    // to open its page first, and a loaded machine takes longer over that than the wait it wants short.
    private readonly TimeSpan _gestureNavigationDeadline =
        gestureNavigationDeadline ?? navigationDeadline ?? TimeSpan.FromSeconds(30);

    // For a navigation the page started on its own; short of the navigation cap, so a server that never
    // answers costs this, not that.
    private static readonly TimeSpan _selfNavigationDeadline = TimeSpan.FromSeconds(10);
    internal const int DefaultOperationTimeoutMs = 15_000;
    private const int ConnectionRetryAttempts = 3;
    private const int ConnectionRetryDelayMs = 2_000;

    // Connecting, then making the first context, each: both run under _initLock, which every browse waits
    // behind, and neither has a bound of its own.
    private readonly TimeSpan _connectDeadline = connectDeadline ?? TimeSpan.FromSeconds(60);

    // A click that changed nothing waits this for what it may have asked for, a popup or a request: past a second on
    // a cold page.
    private readonly TimeSpan _gestureGrace = gestureGrace ?? TimeSpan.FromMilliseconds(1500);

    private PlaywrightHandoffTabs? _handoffTabs;

    private PlaywrightHandoffTabs HandoffTabs => _handoffTabs ??= new PlaywrightHandoffTabs(ContextForAsync, _sessions.Time);

    public Task<string> OpenHandoffAsync(string person, string url, CancellationToken ct = default) =>
        ExecuteWithReconnectAsync(() => HandoffTabs.OpenAsync(person, url, ct));

    public async Task<HandedPage?> HandOverPageAsync(
        string sessionId, string person, string url, CancellationToken ct = default)
    {
        if (_anonymous is not { } anonymous)
        {
            return null;
        }

        var own = await OpenContextOfAsync(person);
        if (await _sessions.LendAsync(sessionId, url, own is null ? [anonymous] : [own, anonymous], ct) is not var (tab, lending))
        {
            return null;
        }

        var id = HandoffTabs.TakeOver(tab.Page, current => _sessions.TakeBack(sessionId, lending, current));
        return new HandedPage(id, AsPerson: ReferenceEquals(tab.Context, own));
    }

    public bool IsHandoffOpen(string handoffId) => HandoffTabs.IsOpen(handoffId);

    public Task CloseHandoffAsync(string handoffId, bool finished = false) => HandoffTabs.CloseAsync(handoffId, finished);

    public Task<IAsyncDisposable> StreamHandoffAsync(
        string handoffId, Func<HandoffFrame, Task> onFrame, Func<IReadOnlyList<HandoffField>, Task>? onFields = null,
        CancellationToken ct = default) =>
        HandoffTabs.StreamAsync(handoffId, onFrame, onFields, ct);

    public Task SendHandoffInputAsync(string handoffId, HandoffInput input, CancellationToken ct = default) =>
        HandoffTabs.SendInputAsync(handoffId, input, ct);

    public IReadOnlyList<string> HandoffUrls(string handoffId) => HandoffTabs.Urls(handoffId);

    public IReadOnlyList<string> HandoffVisitedHosts(string handoffId) => HandoffTabs.VisitedHosts(handoffId);

    public async ValueTask DisposeAsync()
    {
        await _sessions.DisposeAsync();

        try
        {
            await CloseContextsAsync();

            if (_browser != null)
            {
                await _browser.CloseAsync();
            }
        }
        catch (PlaywrightException)
        {
            // A Camoufox connection already dead at shutdown has nothing left to close.
        }

        _playwright?.Dispose();
        _initLock.Dispose();
        GC.SuppressFinalize(this);
    }
}