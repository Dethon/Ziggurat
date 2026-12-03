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
        new(Math.Max(1024, BandTop - 3000), BandTop, IsFree);

    private static int BandTop => Math.Min(EphemeralRangeStart, DockerEphemeralRangeStart);

    public static int GetAvailable() => _pool.Get();

    // A port given back when the lease is disposed: declared before the server that binds it, so the server
    // is stopped first. One given back at the end of a test's body was issued again while the test's
    // `await using` server still held it, and the next test to draw it died on "address already in use".
    public static PortLease Lease() => new(GetAvailable());

    public sealed class PortLease(int port) : IDisposable
    {
        private int _released;

        public int Port => port;

        public static implicit operator int(PortLease lease) => lease.Port;

        public override string ToString() => port.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Release(port);
            }
        }
    }

    // An in-process server on a port of the band, started on another when its port was taken between
    // the probe and the bind. The claim and the probe keep test processes apart and nothing keeps out
    // the rest of the machine: under WSL's mirrored networking Windows shares this port space, and an
    // accounts test once died on "address already in use" at a port just found free. A port lost that
    // way stays claimed, so this process does not offer it again.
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
        next ??= GetAvailable;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await start(next);
            }
            catch (Exception e) when (attempt < 5 && IsAddressInUse(e))
            {
            }
        }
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

    // For a fixture that has stopped whatever it bound; the number becomes issuable again, and the
    // probe still has the last word when it is.
    public static void Release(int port)
    {
        _pool.Release(port);
        PortClaims.Machine.Release(port);
    }

    // Claimed for this process first, across every test process on the machine (PortClaims), then
    // probed: a port another run holds is never ours to try, and one something else binds is let go.
    private static bool IsFree(int port)
    {
        if (!PortClaims.Machine.TryClaim(port))
        {
            return false;
        }

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            PortClaims.Machine.Release(port);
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