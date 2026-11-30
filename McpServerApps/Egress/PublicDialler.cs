using System.Net;
using System.Net.Sockets;

namespace McpServerApps.Egress;

// The one way this server reaches an address an app chose: the check browser's tunnels (CheckEgress) and
// whatever HTTP client is built on it (CreateHandler). An app's code names the host, and a name it controls
// can answer anything, so what is judged is what is dialled.
//
// - **Resolved once, every address judged**: all of them must be public (EgressAddresses), so one public
//   answer cannot carry a private one.
// - **Dialled at a judged address, never the name again**: a name that answers differently the second time
//   (DNS rebinding) reaches nothing it was not judged on. A new connection is a new judgment.
public sealed class PublicDialler(IEgressNetwork network)
{
    private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(10);

    public async Task<Dialled> DialAsync(string host, int port, CancellationToken ct)
    {
        IReadOnlyList<IPAddress> addresses;
        using (var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            resolving.CancelAfter(_deadline);
            try
            {
                addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await network.ResolveAsync(host, resolving.Token);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return new Dialled.Unresolved();
            }
        }

        if (addresses.Count == 0 || addresses.Any(a => !EgressAddresses.IsPublic(a)))
        {
            return new Dialled.NotPublic(addresses);
        }

        foreach (var address in addresses)
        {
            using var dialling = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dialling.CancelAfter(_deadline);
            try
            {
                return new Dialled.Reached(await network.DialAsync(new IPEndPoint(address, port), dialling.Token));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // The next judged address, if there is one.
            }
        }

        return new Dialled.Unanswered();
    }

    // An HTTP client's handler whose every connection this dials. TLS is still held to the name asked for.
    // Nothing goes round it or adds to a request: no proxy, which would dial unjudged; no redirect followed,
    // since the caller judges each hop; no cookie kept; no trace header. Used for HTTP/1.1 and HTTP/2 alone,
    // as HttpClient asks by default: HTTP/3 connects without the callback.
    public SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        ConnectCallback = async (context, ct) =>
        {
            var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
            return await DialAsync(host, port, ct) switch
            {
                Dialled.Reached { Stream: var stream } => stream,
                Dialled.NotPublic => throw new NotPublicAddressException(host),
                Dialled.Unresolved => throw new IOException($"{host} does not resolve."),
                _ => throw new IOException($"{host}:{port} did not answer.")
            };
        }
    };
}

// What dialling a host came to.
public abstract record Dialled
{
    public sealed record Reached(Stream Stream) : Dialled;

    // Not every address is public (or it answered with none): nothing was dialled.
    public sealed record NotPublic(IReadOnlyList<IPAddress> Addresses) : Dialled;

    public sealed record Unresolved : Dialled;

    public sealed record Unanswered : Dialled;
}

// A host this server never dials for an app, whatever it is asked. HttpClient throws what its connection
// threw inside an HttpRequestException of its own, so this is that one's InnerException. Its message names
// the host, which the app chose, so it goes into no log.
public sealed class NotPublicAddressException(string host) : Exception($"{host} is no public address.");

// The network the dialler resolves and dials on: the machine's own in the deployment, one a test arranges
// in its own tests. The judgment of an address (EgressAddresses) sits above it and never changes.
public interface IEgressNetwork
{
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct);

    Task<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct);
}

public sealed class SystemEgressNetwork : IEgressNetwork
{
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
        await Dns.GetHostAddressesAsync(host, ct);

    public async Task<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}