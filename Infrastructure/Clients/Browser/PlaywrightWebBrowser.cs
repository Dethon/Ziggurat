using Domain.Contracts;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The Camoufox browser behind web_browse, web_snapshot, web_action, view_image and web_screenshot. The tab
// pool and its walls are BrowserSessionManager's; this carries pages to it and reads them.
//   PlaywrightWebBrowser.cs              fields, handoff forwarding, teardown
//   PlaywrightWebBrowser.Navigate.cs     web_browse's entry, later windows, the error envelopes
//   PlaywrightWebBrowser.BrowsePage.cs   loading one page: commit, captcha, gate, overlays, re-ask
//   PlaywrightWebBrowser.Settling.cs     waiting for a page to stop changing or finish leaving
//   PlaywrightWebBrowser.PageContent.cs  stamping images, stripping noise, JSON-LD
//   PlaywrightWebBrowser.Gates.cs        DataDome captchas and Amazon's click-through gate
//   PlaywrightWebBrowser.Snapshot.cs     web_snapshot, numbered captures, the action diff
//   PlaywrightWebBrowser.Actions.cs      web_action: acting on a ref, back, popups
//   PlaywrightWebBrowser.Images.cs       view_image fetches and web_screenshot
//   PlaywrightWebBrowser.Contexts.cs     the anonymous and per-person contexts, their state
//   PlaywrightWebBrowser.Connection.cs   connecting, and reconnecting a dropped connection
//   PlaywrightWebBrowser.EscapeHatch.cs  what tests arrange and read pages through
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
    TimeProvider? clock = null,
    string? timeZone = null)
    : IWebBrowser, IHandoffBrowser, IPersonContexts, IAsyncDisposable
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    // The anonymous context, shared by every browse that is not made as a person; it carries no
    // person's cookies. Further contexts join _contexts as they are made, and every one of them
    // dies with the connection that made it.
    private IBrowserContext? _anonymous;
    private readonly List<IBrowserContext> _contexts = [];

    // One context per person, made on that person's first browse over this connection. A task, so
    // two parallel first browses share one context rather than racing to make two.
    private readonly Dictionary<string, Task<IBrowserContext>> _personContexts = [];
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly BrowserSessionManager _sessions = new(
        timeProvider: clock,
        idleTimeout: idleTimeout ?? TimeSpan.FromMinutes(30),
        pruneInterval: TimeSpan.FromMinutes(5),
        tabCap: tabCap,
        workDeadline: workDeadline);
    private readonly ModalDismisser _modalDismisser = modalDismisser ?? new ModalDismisser();
    private readonly IMetricsPublisher _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
    private readonly AccessibilitySnapshotService _snapshotService = new();
    private bool _initialized;
    // Bumped under _initLock per connection, so a reconnect replaces only the connection that failed, never
    // one another caller already re-established.
    private long _connectionGeneration;
    public const string DefaultTimeZone = "Europe/Madrid";
    private const int MaxCaptchaRetries = 2;
    private const int MaxFollowedNavigations = 3;

    // Each step of a navigation. Playwright times these by the system's clock, so a test of a page that never
    // gets there names its own; every other wait here goes by the sessions'.
    private readonly float _navigationTimeoutMs =
        (float)(navigationDeadline ?? TimeSpan.FromSeconds(30)).TotalMilliseconds;

    // A navigation the page started on its own, before it is read as it stands. Short of the navigation cap:
    // a server that never answers costs this, not that.
    private static readonly TimeSpan _selfNavigationDeadline = TimeSpan.FromSeconds(10);
    private const int DefaultOperationTimeoutMs = 15_000;
    private const int ConnectionRetryAttempts = 3;
    private const int ConnectionRetryDelayMs = 2_000;

    // Connecting, then making the first context, each. Both run under _initLock, which every browse waits
    // behind, and neither has a bound of its own: a driver failing to start can leave it unanswered for ever.
    private readonly TimeSpan _connectDeadline = connectDeadline ?? TimeSpan.FromSeconds(60);

    // A click that changed nothing it can see waits this for a popup it may have opened: reported once the new
    // page says it is ready, tens of milliseconds usually, past a second on a cold one.
    private static readonly TimeSpan _popupGrace = TimeSpan.FromMilliseconds(1500);

    private PlaywrightHandoffTabs? _handoffTabs;

    private PlaywrightHandoffTabs HandoffTabs => _handoffTabs ??= new PlaywrightHandoffTabs(ContextForAsync);

    public Task<string> OpenHandoffAsync(string person, string url, CancellationToken ct = default) =>
        ExecuteWithReconnectAsync(() => HandoffTabs.OpenAsync(person, url, ct));

    public bool IsHandoffOpen(string handoffId) => HandoffTabs.IsOpen(handoffId);

    public Task CloseHandoffAsync(string handoffId) => HandoffTabs.CloseAsync(handoffId);

    public Task<IAsyncDisposable> StreamHandoffAsync(
        string handoffId, Func<HandoffFrame, Task> onFrame, Func<IReadOnlyList<HandoffField>, Task>? onFields = null,
        CancellationToken ct = default) =>
        HandoffTabs.StreamAsync(handoffId, onFrame, onFields, ct);

    public Task SendHandoffInputAsync(string handoffId, HandoffInput input, CancellationToken ct = default) =>
        HandoffTabs.SendInputAsync(handoffId, input, ct);

    public IReadOnlyList<string> HandoffVisitedHosts(string handoffId) => HandoffTabs.VisitedHosts(handoffId);

    public async Task CloseSessionAsync(string sessionId, CancellationToken ct = default)
    {
        await _sessions.CloseAsync(sessionId);
    }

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