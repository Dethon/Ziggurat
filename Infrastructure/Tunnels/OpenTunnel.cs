using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Agents;
using Mcp.Hosting.Tunnel;

namespace Infrastructure.Tunnels;

// One opening of one household server's tunnel: a connection generation in ADR 0012's sense. Its
// server, its household and the synthetic address the agent reaches it at stay what they were
// admitted as for as long as it is open; a server that reconnects is a new OpenTunnel with a new
// generation, and nothing carries over from the old one.
//
// The agent reaches the server through Client, an HttpClient whose every connection is a stream of
// this tunnel to the server's /mcp listener — nothing it sends goes onto the network. Each request
// presents the tunnel's credential to the server's /mcp gate, which asks for exactly that, and is
// preceded by the agent's keys whenever they have changed since the server was last handed them.
public sealed class OpenTunnel : ITunnelOpening, IAsyncDisposable
{
    private readonly TunnelMux _mux;
    private readonly SigningKeyStore _keys;
    private readonly ResumeGrant? _resume;
    private readonly Lock _sendingKeys = new();
    private readonly SocketsHttpHandler _connections;
    private readonly CancellationTokenSource _closing = new();
    private readonly CancellationTokenSource _closed;
    private readonly ConcurrentDictionary<string, HttpMessageInvoker> _forwarding = new(StringComparer.Ordinal);
    private string _sentKeys;

    internal OpenTunnel(
        TunnelCredentialVerified credential,
        string presented,
        long generation,
        DateTimeOffset openedAt,
        TunnelMux mux,
        SigningKeyStore keys,
        ResumeGrant? resume)
    {
        TenantId = credential.TenantId;
        ServerName = credential.ServerName;
        CredentialId = credential.CredentialId;
        Home = credential.Home;
        Address = ServerAddress.Tunnelled(credential.TenantId, credential.ServerName);
        Generation = generation;
        OpenedAt = openedAt;
        Presented = presented;
        _mux = mux;
        _keys = keys;
        _resume = resume;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, mux.Closed);
        Closed = _closed.Token;
        _sentKeys = keys.PublishedKeys.ToJson();
        _connections = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) => await OpenStreamAsync(TunnelProtocol.McpTag, ct),
            // A stream is not a socket that goes stale on its own: it lasts until either end closes it
            // or the tunnel goes, so the pool keeps it as long as the tunnel lives.
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan
        };
        Client = new HttpClient(new RelayHandler(this, _connections), disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public string TenantId { get; }

    public string ServerName { get; }

    public string CredentialId { get; }

    // The operator's own household, as the accounts service said when it verified the credential: the
    // one whose servers the deployment's channel endpoints name.
    public bool Home { get; }

    // What the agent dials this opening at, bound to it: its tools are this generation's (ADR 0012),
    // and a call made after it closed fails as the server going offline.
    public McpServerEndpoint Endpoint => McpServerEndpoint.Relayed(Address, Client, Generation, Closed, this);

    // The same, for a machine: dynamic, so a tunnel that closes between a session's compose and its
    // dial costs that session the mount and nothing else (ADR 0027).
    public McpServerEndpoint OutpostEndpoint => McpServerEndpoint.RelayedOutpost(Address, Client, Generation, Closed, this);

    // What the agent's call tokens for this server are signed for, its tools qualified with and its
    // prompts cached under.
    public ServerAddress Address { get; }

    // Increases with every opening of any tunnel, so two openings of one server are never confused.
    public long Generation { get; }

    public DateTimeOffset OpenedAt { get; }

    public HttpClient Client { get; }

    // Until it closes, paused or not: what is already going through it goes on, and waits while it is
    // paused. Whoever would start something asks IsConnected.
    public bool IsOpen => !_closing.IsCancellationRequested && !_mux.IsClosed;

    // Whether its connection has dropped and it may still be carried on.
    public bool IsPaused => IsOpen && _mux.IsPaused;

    public bool IsConnected => IsOpen && _mux.IsConnected;

    public long Resumes => _mux.Resumes;

    public Task<bool> ConnectedAsync(CancellationToken ct) => _mux.ConnectedAsync(ct);

    public Task DroppedAsync(CancellationToken ct) => _mux.DroppedAsync(ct);

    // Completes once it has closed, and why it did, where an end said.
    internal Task Completion => _mux.Completion;

    internal string? Reason => _mux.Reason;

    internal int OpenStreams => _mux.OpenStreams;

    internal int Outstanding => _mux.Outstanding;

    // Whether what the other end may not have had, sent or not, says this.
    internal bool Holds(string words) => _mux.Holds(System.Text.Encoding.UTF8.GetBytes(words));

    internal long Held => _mux.Held;

    // The home household's server of that name: what a request naming no household is for
    // (TunnelRegistry.FindHome), and what a channel endpoint named by server name follows.
    public bool IsHome(string serverName) => Home && ServerName == serverName;

    // Cancelled once the tunnel is closing or closed, by either end. Taken once, so a consumer that
    // reads it after the tunnel is gone and disposed still gets a token that says so.
    public CancellationToken Closed { get; }

    // The credential the tunnel was opened with, which its server's /mcp asks for. Held only while the
    // tunnel is open and never written anywhere.
    internal string Presented { get; }

    // What the server is told on open: who it is, the name its tokens are signed for, the keys and, on
    // protocol 2, what it needs to carry the tunnel on.
    internal TunnelAdmitted Admitted => new(TenantId, ServerName, Address.Name, _sentKeys, _resume);

    // What TunnelForwarder sends an exchange arriving at the agent through, to the listener this tag
    // names: the mcp listener's presents the credential as Client does, any other presents nothing.
    // Its own pool rather than Client's, set as a reverse proxy's must be — a cookie a response sets
    // is the browser's, never kept here for whoever comes next, and a redirect or a compressed body
    // is passed on as it came.
    internal HttpMessageInvoker Forwarding(string tag) =>
        _forwarding.GetOrAdd(tag, t => new HttpMessageInvoker(
            new RelayHandler(this, new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) => await OpenStreamAsync(t, ct),
                PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
                UseCookies = false,
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                ActivityHeadersPropagator = null
            }, presents: t == TunnelProtocol.McpTag),
            disposeHandler: true));

    // Whether this id is the one this opening is carried on by. Compared in fixed time, as every secret is.
    internal bool IsCarriedOnBy(string id) =>
        _resume is { } resume
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(id), Encoding.UTF8.GetBytes(resume.Id));

    // Whether a credential verified now is still the one this opening was admitted on: the household,
    // the server and whether it is the home are what it stays for as long as it is open.
    internal bool WasAdmittedOn(TunnelCredentialVerified credential) =>
        credential.CredentialId == CredentialId && credential.TenantId == TenantId
        && credential.ServerName == ServerName && credential.Home == Home;

    // Whether this is the credential it was opened with. Compared in fixed time.
    internal bool WasOpenedWith(string presented) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(Presented));

    internal Task<Resumption> ResumeAsync(TunnelSocket socket, TunnelResume asked, CancellationToken ct) =>
        IsOpen
            ? _mux.ResumeAsync(socket, asked.Received, asked.Attempt, answers: true, ct)
            : Task.FromResult<Resumption>(new Resumption.Impossible());

    internal Task<TunnelStream> OpenStreamAsync(string tag, CancellationToken ct) =>
        IsOpen
            ? _mux.OpenAsync(tag, ct)
            : throw new IOException($"the tunnel of {ServerName} closed");

    // Read off the store on every exchange: it notices a rotation when its file changes, and a key the
    // store now signs with must reach the server before the call it signed. It is queued ahead of that
    // call, so there is nothing to wait for.
    internal void SendKeysIfChanged()
    {
        var published = _keys.PublishedKeys.ToJson();
        if (published == Volatile.Read(ref _sentKeys))
        {
            return;
        }

        lock (_sendingKeys)
        {
            if (published != _sentKeys)
            {
                _mux.SendControl(new TunnelKeys(published));
                Volatile.Write(ref _sentKeys, published);
            }
        }
    }

    internal async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        if (!_closing.IsCancellationRequested)
        {
            await _closing.CancelAsync();
            await _mux.CloseAsync(status, reason);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await _mux.DisposeAsync();
        _connections.Dispose();
        foreach (var invoker in _forwarding.Values)
        {
            invoker.Dispose();
        }

        _closed.Dispose();
    }
}