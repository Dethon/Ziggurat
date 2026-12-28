using System.Diagnostics;
using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;

namespace Tests.Integration.Fixtures;

// One collection's view of a Camoufox. The container and the browser server live in
// CamoufoxBackend and are refcounted across every collection naming the same pool; a fixture
// instance owns nothing of its own.
public class PlaywrightWebBrowserFixture : IAsyncLifetime
{
    private CamoufoxBackend? _backend;

    protected virtual string Pool => CamoufoxBackend.SharedPool;

    private CamoufoxBackend Backend =>
        _backend ?? throw new InvalidOperationException("Backend not acquired. Call InitializeAsync first.");

    public PlaywrightWebBrowser Browser => Backend.Browser;
    public bool IsAvailable => true;
    public string? InitializationError => null;

    // The Camoufox WebSocket the Browser is connected to. Exposed so tests that need a raw
    // Playwright connection (e.g. verifying the server survives a hostile page) can reach the
    // same backend without standing up their own container.
    public string? WsEndpoint => _backend?.WsEndpoint;

    public virtual async Task InitializeAsync() => _backend = await CamoufoxBackend.AcquireAsync(Pool);

    public virtual Task DisposeAsync() => CamoufoxBackend.ReleaseAsync(Pool);

    // Clears cookies on the one page context every fixture.Browser session shares, which is why
    // the classes that call it stay serialised together in SharedBrowser — and why calling it is
    // the marker that keeps them there. See PlaywrightCollectionLayoutTests.
    public Task ClearContextStateAsync() => Browser.ClearCookiesAsync();

    // JS-heavy live pages render form elements client-side after
    // navigation, so asserting on a single snapshot taken right after NavigateAsync is a race.
    // Waits for the actual condition instead of guessing at a fixed delay.
    public async Task<string> WaitForSnapshotAsync(
        string sessionId,
        Func<string, bool> predicate,
        string description,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(15);
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        var start = Stopwatch.GetTimestamp();

        string? lastError = null;
        while (true)
        {
            var result = await Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            lastError = result.ErrorMessage;
            if (result is { ErrorMessage: null, Snapshot: not null } && predicate(result.Snapshot))
            {
                return result.Snapshot;
            }

            if (Stopwatch.GetElapsedTime(start) >= effectiveTimeout)
            {
                throw new TimeoutException(
                    $"Timed out after {effectiveTimeout.TotalSeconds:0}s waiting for {description}. " +
                    $"Last snapshot error: {lastError ?? "none"}.");
            }

            await Task.Delay(interval);
        }
    }
}

// The classes that time a production code path and assert on the milliseconds take this instead:
// same fixture, a browser server nothing else is driving. What they measure is real latency
// through a real browser, so a server answering three other collections at once is not a slower
// version of the same reading — it is a different one, and the run that asked for it failed every
// budget in both classes.
public sealed class QuietBrowserFixture : PlaywrightWebBrowserFixture
{
    private IPlaywright? _driver;

    protected override string Pool => CamoufoxBackend.QuietPool;

    private IPage? _page;

    // A raw connection to that browser server for the classes that time a call on a page they fill
    // themselves (BlankPageAsync). Its driver is this fixture's and not the run's shared one
    // (TestPlaywright), whose one Node loop every other lane is talking through; and it is one for the
    // collection, where a driver started for every case was a Node process each.
    public IBrowser? Connection { get; private set; }

    // The lane's one page, empty. Loaded blank and not only filled again: what a page's own scripts left
    // running outlives SetContentAsync.
    public async Task<IPage> BlankPageAsync()
    {
        _page ??= await Connection!.NewPageAsync();
        await _page.GotoAsync("about:blank");
        return _page;
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        if (string.IsNullOrEmpty(WsEndpoint))
        {
            return;
        }

        _driver = await Playwright.CreateAsync();
        Connection = await _driver.Firefox.ConnectAsync(WsEndpoint);
    }

    public override async Task DisposeAsync()
    {
        try
        {
            if (Connection is not null)
            {
                await Connection.CloseAsync();
            }
        }
        catch (PlaywrightException)
        {
            // A connection already gone at the collection's end has nothing left to close.
        }

        _driver?.Dispose();
        await base.DisposeAsync();
    }
}

// The classes that only ever drive sessions they opened themselves take this: same fixture, a third
// backend. They share no state any other class can observe — each opens a GUID session and closes
// it — so the only thing that ever forced them to wait for the cookie-clearing classes was being in
// the same collection. On their own backend they run beside that chain, which is where the suite's
// last twenty seconds went.
public sealed class IsolatedSessionBrowserFixture : PlaywrightWebBrowserFixture
{
    private static int _lanes;

    // A backend per lane (each collection below holds its own instance of this fixture): four lanes
    // browsing one Camoufox at once lost a popup now and then under the full suite's load, which the
    // one chain they replaced never did, and a container per lane starts in parallel at the same
    // moment the one did.
    protected override string Pool { get; } =
        $"{CamoufoxBackend.IsolatedPool}-{Interlocked.Increment(ref _lanes)}";
}

// Three collections, so the browser-integration classes run at once rather than as a single serial
// chain — which was as long as all their spans added up to, and on a slow run was what the whole
// suite finished behind.
//
// Timing is whether a class asserts on elapsed time: those get a backend to themselves and stay
// serialised internally so the two of them do not measure each other. The rest split on whether a
// class clears the fixture's cookies, which reaches the one context every session on that backend
// shares — those stay serialised together in SharedBrowser. Everything else opens a GUID session
// and closes it, observing nothing another class can touch, so IsolatedSessions gives them a third
// backend to run on beside that chain. PlaywrightCollectionLayoutTests holds all three rules.
[CollectionDefinition(PlaywrightCollections.SharedBrowser)]
public class PlaywrightWebBrowserIntegrationCollection : ICollectionFixture<PlaywrightWebBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.Timing)]
public class PlaywrightTimingCollection : ICollectionFixture<QuietBrowserFixture>;

// The isolated classes are several collections rather than one, each on a backend of its own: they
// observe nothing of each other, so a single collection only serialised them, and its chain was the
// suite's tail. They mostly wait rather than work, so a lane costs its container's start (some four
// seconds of a core) and little else. Classes are spread by their measured length, and no lane is to hold
// much over forty seconds when these run alone, which is about a minute under the full run: past that,
// one more lane (PlaywrightCollections.IsolatedSessionLanes), or its waiting cases SideBySide.
[CollectionDefinition(PlaywrightCollections.IsolatedSessionsA)]
public class PlaywrightIsolatedSessionsACollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsB)]
public class PlaywrightIsolatedSessionsBCollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsC)]
public class PlaywrightIsolatedSessionsCCollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsD)]
public class PlaywrightIsolatedSessionsDCollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsE)]
public class PlaywrightIsolatedSessionsECollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsF)]
public class PlaywrightIsolatedSessionsFCollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsG)]
public class PlaywrightIsolatedSessionsGCollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

[CollectionDefinition(PlaywrightCollections.IsolatedSessionsH)]
public class PlaywrightIsolatedSessionsHCollection : ICollectionFixture<IsolatedSessionBrowserFixture>;

public static class PlaywrightCollections
{
    public const string SharedBrowser = "PlaywrightWebBrowserIntegration";
    public const string Timing = "Playwright.Timing";
    public const string IsolatedSessionsA = "Playwright.IsolatedSessions.A";
    public const string IsolatedSessionsB = "Playwright.IsolatedSessions.B";
    public const string IsolatedSessionsC = "Playwright.IsolatedSessions.C";
    public const string IsolatedSessionsD = "Playwright.IsolatedSessions.D";
    public const string IsolatedSessionsE = "Playwright.IsolatedSessions.E";
    public const string IsolatedSessionsF = "Playwright.IsolatedSessions.F";
    public const string IsolatedSessionsG = "Playwright.IsolatedSessions.G";
    public const string IsolatedSessionsH = "Playwright.IsolatedSessions.H";

    public static readonly IReadOnlyList<string> IsolatedSessionLanes =
    [
        IsolatedSessionsA, IsolatedSessionsB, IsolatedSessionsC, IsolatedSessionsD, IsolatedSessionsE,
        IsolatedSessionsF, IsolatedSessionsG, IsolatedSessionsH
    ];
}