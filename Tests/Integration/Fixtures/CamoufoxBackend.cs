using System.IO.Compression;
using Docker.DotNet;
using Docker.DotNet.Models;
using Domain.Contracts;
using Domain.Judgments;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Infrastructure.Clients.Browser;
using Tests.Integration.Clients;

namespace Tests.Integration.Fixtures;

// A Camoufox behind the browser-integration collections, owned process-wide rather than per
// fixture, refcounted, and torn down when the last collection using it lets go.
//
// Those classes used to be one collection, which is what xUnit serialises: their spans added up to
// about a minute, and on a run where the browser tests were the slow half that sum was the run's
// tail. They run at once now, and the only reason that is affordable is that they keep sharing a
// backend — a browser server per collection would cost more in start-up than the serialisation ever
// cost in waiting.
//
// Some classes here time production code paths and assert on the milliseconds: the modal dismisser
// must clear a page with no modals in under 800ms, and the stability wait must return in under 550ms.
// A browser server handing out pages to three other collections at the same time does not answer in
// those budgets, and the run where it was asked to failed all three of those assertions — so the
// timing classes take a server nothing else is driving. Which class belongs to which is held by
// PlaywrightCollectionLayoutTests.
internal sealed class CamoufoxBackend
{
    internal const string QuietPool = "quiet";
    internal const string IsolatedPool = "isolated";

    private const string CamoufoxImageName = "camoufox:latest";

    // The saved device the image's own build is checked against, for every browser here. Left to draw one, each
    // container was another machine every run, and one drawn as Linux had the launcher start the browser twice:
    // once only to ask it what it draws with. CamoufoxFingerprintPinTests is where a device is drawn.
    private static readonly Lazy<byte[]> _device = new(() =>
    {
        using var saved = new GZipStream(
            File.OpenRead(Path.Combine(
                E2E.Fixtures.TestHelpers.FindSolutionRoot(), "DockerCompose", "camoufox", "fingerprint-fixture.json.gz")),
            CompressionMode.Decompress);
        using var device = new MemoryStream();
        saved.CopyTo(device);
        return device.ToArray();
    });

    private static readonly Lock _gate = new();
    private static readonly Dictionary<string, (Task<CamoufoxBackend> Started, int Refs)> _pools = [];

    private IContainer? _container;
    private string? _initializationError;

    // For a gesture that is expected to land, and a frame that is expected to answer. The five seconds a person is made
    // to wait, and the three a frame is given, ran out on ones that did, with two suites at once and every file read off
    // the disk again.
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public PlaywrightWebBrowser Browser { get; private set; } = null!;

    // The same server, for a gesture that never lands and is waited out. Connected at its first use.
    public PlaywrightWebBrowser Impatient => _impatient ??= new PlaywrightWebBrowser(
        browserFactory: TestPlaywright.Camoufox(WsEndpoint!), gestureDeadline: TimeSpan.FromSeconds(1));

    private PlaywrightWebBrowser? _impatient;

    public string? WsEndpoint { get; private set; }

    public static async Task<CamoufoxBackend> AcquireAsync(string pool)
    {
        Task<CamoufoxBackend> started;
        lock (_gate)
        {
            var held = _pools.GetValueOrDefault(pool);
            started = held.Started ?? StartAsync(pool);
            _pools[pool] = (started, held.Refs + 1);
        }

        return await started;
    }

    public static async Task ReleaseAsync(string pool)
    {
        Task<CamoufoxBackend> started;
        lock (_gate)
        {
            if (_pools.GetValueOrDefault(pool) is not { Started: { } held } entry)
            {
                return;
            }

            if (entry.Refs > 1)
            {
                _pools[pool] = (held, entry.Refs - 1);
                return;
            }

            _pools.Remove(pool);
            started = held;
        }

        try
        {
            var backend = await started;
            await backend.StopAsync();
        }
        catch
        {
            // One that never started has nothing to dispose; the failure already reached whoever
            // awaited the acquire.
        }
    }

    private static async Task<CamoufoxBackend> StartAsync(string pool)
    {
        var backend = new CamoufoxBackend();

        // Try local wsEndpoint first (faster if Camoufox is already running) — but never for the
        // quiet pool, whose whole point is a server nothing else is driving. A developer's local
        // Camoufox is exactly the server the other pools would also be handed, and the timing
        // classes would then be measuring it under the other collections' load.
        var local = pool != QuietPool && await backend.TryInitializeLocalAsync();
        if (local || await backend.TryInitializeContainerAsync(ownDriver: pool == QuietPool))
        {
            return backend;
        }

        throw new InvalidOperationException(
            $"Could not initialize Camoufox browser. {backend._initializationError}");
    }

    private async Task<bool> TryInitializeLocalAsync()
    {
        var localWsEndpoint = Environment.GetEnvironmentVariable("CAMOUFOX__WSENDPOINT");
        if (string.IsNullOrEmpty(localWsEndpoint))
        {
            return false;
        }

        try
        {
            Browser = new PlaywrightWebBrowser(
                browserFactory: TestPlaywright.Camoufox(localWsEndpoint), gestureDeadline: Patience, frameDeadline: Patience);
            // Warmed on a routed page: a third party's answering is no part of the browser being ready.
            await HermeticPage.EnsureRouteAsync(Browser);
            WsEndpoint = localWsEndpoint;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var request = new BrowseRequest(
                SessionId: "test-init",
                Url: HermeticPage.AnchorUrl,
                MaxLength: 1000)
            { Caller = JudgmentCaller.None };
            var result = await Browser.NavigateAsync(request, cts.Token);

            if (result.Status == BrowseStatus.Success)
            {
                await Browser.CloseSessionAsync("test-init");
                return true;
            }

            await Browser.DisposeAsync();
            _initializationError = result.ErrorMessage;
            return false;
        }
        catch (Exception ex)
        {
            _initializationError = $"Local Camoufox failed: {ex.Message}";
            await Browser.DisposeAsync();
            return false;
        }
    }

    private static async Task<bool> CamoufoxImageExistsAsync()
    {
        try
        {
            using var client = new DockerClientBuilder().Build();
            // An inspect, not a filtered listing: Docker Desktop reads every image for a listing, seconds of a core.
            await client.Images.InspectImageAsync(CamoufoxImageName);
            return true;
        }
        catch
        {
            // If the image cannot be queried, fall back to building it.
            return false;
        }
    }

    // The quiet pool's browser keeps a driver of its own too: its classes time production paths, and the run's
    // shared driver (TestPlaywright) carries every other browser class's traffic.
    private async Task<bool> TryInitializeContainerAsync(bool ownDriver)
    {
        try
        {
            ContainerBuilder containerBuilder;
            if (await CamoufoxImageExistsAsync())
            {
                // Reuse the existing image. Rebuilding via ImageFromDockerfileBuilder
                // would inject a fresh org.testcontainers.session-id label, producing
                // a new image id every run and orphaning the prior 7GB image as a
                // dangling layer even though the build is a full cache hit.
                containerBuilder = TestContainers.Container(CamoufoxImageName);
            }
            else
            {
                var solutionRoot = E2E.Fixtures.TestHelpers.FindSolutionRoot();
                var dockerfileDir = Path.Combine(solutionRoot, "DockerCompose", "camoufox");

                var image = new ImageFromDockerfileBuilder()
                    .WithDockerfileDirectory(dockerfileDir)
                    .WithDockerfile("Dockerfile")
                    .WithName(CamoufoxImageName)
                    .WithDeleteIfExists(false)
                    .WithCleanUp(false)
                    .Build();

                using var buildCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                await image.CreateAsync(buildCts.Token);

                containerBuilder = TestContainers.Container(image);
            }

            _container = containerBuilder
                .WithPortBinding(9377, true)
                .WithResourceMapping(_device.Value, FilePath.Of("/data/fingerprint.json"))
                // Docker's default /dev/shm is 64MB, which is where a browser puts its shared
                // graphics and IPC buffers — the documented cause of a browser dying under load in
                // a container, and this suite drives parallel sessions through one. Every browser
                // collection rides on this container: when the server went down mid-run, nineteen
                // tests failed together on a closed WebSocket, none of them for a reason of their
                // own. The compose service survives the same crash because it is set to restart;
                // nothing restarts this one.
                .WithCreateParameterModifier(p =>
                    (p.HostConfig ??= new()).ShmSize = 1024L * 1024 * 1024)
                // Firefox keeps its profile there and waits for it to be written: while images were
                // being built, logins that take three seconds took up to eighteen, and one waited
                // out a navigation's thirty.
                .WithTmpfsMount("/tmp")
                .WithWaitStrategy(Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(r => r.ForPort(9377).ForPath("/json")))
                .Build();

            using var startCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await _container.StartPatientlyAsync(startCts.Token);

            var host = _container.Hostname;
            var port = _container.GetMappedPublicPort(9377);

            WsEndpoint = $"ws://{host}:{port}/browser";
            Browser = ownDriver
                ? new PlaywrightWebBrowser(wsEndpoint: WsEndpoint)
                : new PlaywrightWebBrowser(browserFactory: TestPlaywright.Camoufox(WsEndpoint), gestureDeadline: Patience, frameDeadline: Patience);
            // Warmed on a routed page: a third party's answering is no part of the browser being ready.
            await HermeticPage.EnsureRouteAsync(Browser);

            using var warmupCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var request = new BrowseRequest(
                SessionId: "test-init",
                Url: HermeticPage.AnchorUrl,
                MaxLength: 1000)
            { Caller = JudgmentCaller.None };
            var result = await Browser.NavigateAsync(request, warmupCts.Token);

            if (result.Status == BrowseStatus.Success)
            {
                await Browser.CloseSessionAsync("test-init");
                return true;
            }

            _initializationError = $"Container browser failed: {result.ErrorMessage}";
            return false;
        }
        catch (Exception ex)
        {
            _initializationError = $"Container initialization failed: {ex.Message}";
            return false;
        }
    }

    private async Task StopAsync()
    {
        if (_impatient is not null)
        {
            await _impatient.DisposeAsync();
        }

        await Browser.DisposeAsync();
        if (_container != null)
        {
            await _container.DisposeAsync();
        }

        // Image is intentionally not disposed to preserve Docker layer cache across test runs
    }
}