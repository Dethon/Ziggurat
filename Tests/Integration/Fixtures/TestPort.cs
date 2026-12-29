using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;

namespace Tests.Integration.Fixtures;

public static class TestPort
{
    // Where the kernel's own ephemeral range begins. Binding port zero draws from it, and so does
    // every outbound socket and every container publishing a random host port — which is what made
    // the old probe unsafe: it handed back a number the kernel was still free to give to somebody
    // else before the caller bound it. Ports are taken from below this instead, where nothing is
    // assigned unless it is asked for by number.
    public static readonly int EphemeralRangeStart = ReadEphemeralRangeStart();

    // Where Docker's daemon begins handing out random host ports: its own kernel's range, which is not
    // necessarily this machine's (Docker Desktop's daemon runs in a VM on the kernel default). A
    // container published with a random port can take any number from here up, so the band stays
    // below this too.
    public const int DockerEphemeralRangeStart = 32768;

    // A thousand-wide band was thought to be far more than a run holds, until the full eval tier
    // walked it to its end: seven servers per run, every scenario retried, and nothing given back.
    // What makes a band enough is fixtures releasing their ports on dispose, so the walk only has
    // to cover what is running at once — but a score of older fixtures still hold theirs for the
    // run, and the admin phase's accounts tests took a full run past a thousand, so the band is
    // three thousand wide.
    private static readonly PortPool _pool =
        new(Math.Max(1024, BandTop - 3000), BandTop, PortClaims.Machine.TryClaim);

    private static int BandTop => Math.Min(EphemeralRangeStart, DockerEphemeralRangeStart);

    // A port of the band that nothing listened on a moment ago, for what this process does not bind itself.
    // A server's are drawn inside StartWebAsync or StartAsync; TestPortConformanceTests names each draw
    // anywhere else with its reason.
    public static int GetAvailable()
    {
        while (true)
        {
            var port = Unprobed();
            if (IsFree(port))
            {
                return port;
            }
        }
    }

    // A port of the band claimed for this process across every test process on the machine (PortClaims): one
    // another run holds is never ours to try. Whether anything else has it is not asked: a start finds out as
    // it binds, and draws again.
    //
    // Under WSL's mirrored networking Windows is told of each port listened on, one at a time for the whole
    // machine: 2 ms for a port asked for by number and 11 ms for one the kernel chose, and forty-eight tests
    // starting servers stood in that line with half the cores idle. So nothing here is bound only to ask, and
    // nothing a test starts for itself listens on port 0 (TestPortConformanceTests).
    internal static int Unprobed() => _pool.Get();

    // An in-process server on a port of the band, started on another when something had its port. The claim
    // keeps test processes apart and nothing keeps out the rest of the machine: under WSL's mirrored
    // networking Windows shares this port space, and an accounts test once died on "address already in use"
    // at a port just found free. A port lost that way stays claimed, so this process does not offer it again.
    public static Task<(int Port, WebApplication App)> StartWebAsync(
        Func<int, WebApplication> build, Func<int>? next = null) =>
        StartWebAsync(port => Task.FromResult(build(port)), next);

    public static Task<(int Port, WebApplication App)> StartWebAsync(
        Func<int, Task<WebApplication>> build, Func<int>? next = null) =>
        StartAsync(async draw =>
        {
            var port = draw();
            return (port, await StartedAsync(await build(port)));
        }, next);

    // What StartWebAsync is for anything else: a server on several ports, one that is not a web app, or a
    // group where one is told another's port before that one binds it. `start` draws every port it binds
    // from the draw it is handed, and disposes what it built before it throws; one that throws "address
    // already in use" is called again, and draws fresh ports.
    public static async Task<T> StartAsync<T>(Func<Func<int>, Task<T>> start, Func<int>? next = null)
    {
        // Once, as two suites started together, five ports in a row were taken by something that claims none (a guess:
        // Windows, still letting go of the run before), and five tries were all there were.
        const int tries = 50;
        next ??= Unprobed;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await start(next);
            }
            catch (Exception e) when (attempt < tries && IsAddressInUse(e))
            {
            }
        }
    }

    // A listener of the test's own, started on a port of the band.
    public static TcpListener Listen(IPAddress? on = null)
    {
        while (true)
        {
            var listener = new TcpListener(on ?? IPAddress.Loopback, Unprobed());
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException e) when (IsAddressInUse(e))
            {
                listener.Dispose();
            }
        }
    }

    // Stopped, and its port given back.
    public static void Stop(TcpListener listener)
    {
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Release(port);
    }

    // A built app started, or stopped and disposed before the failure is thrown, for a start handed to
    // StartAsync: a hosted service that bound its own port before Kestrel lost one (a tunnelled server's
    // back-calls) lets it go when it is stopped, which disposing alone does not do.
    public static async Task<WebApplication> StartedAsync(WebApplication app)
    {
        try
        {
            await app.StartAsync();
            return app;
        }
        catch
        {
            using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await app.DisposeAsync();
            throw;
        }
    }

    private static bool IsAddressInUse(Exception? e) =>
        e is not null && (e is AddressInUseException
                          || e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                          || IsAddressInUse(e.InnerException));

    // For a fixture that has stopped whatever it bound; the number becomes issuable again. The claim goes
    // first: a draw that found the number back in the pool and still claimed would burn it.
    public static void Release(int port)
    {
        PortClaims.Machine.Release(port);
        _pool.Release(port);
    }

    private static bool IsFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // Linux states the range in a two-number file; anywhere else, the IANA-registered start of the
    // dynamic range is the safe assumption. Either way this only has to be a lower bound on what
    // the kernel allocates, because the band sits underneath it.
    private static int ReadEphemeralRangeStart()
    {
        const int fallback = 32768;
        try
        {
            const string path = "/proc/sys/net/ipv4/ip_local_port_range";
            if (!File.Exists(path))
            {
                return fallback;
            }

            var low = File.ReadAllText(path).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return low.Length > 0 && int.TryParse(low[0], out var parsed) ? parsed : fallback;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }
}