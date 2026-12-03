using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Agent.App;
using Agent.Modules;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Clients.Accounts;
using Infrastructure.Tunnels;
using Mcp.Hosting;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using StackExchange.Redis;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit;

namespace Tests.Integration.Tunnels;

// The relay as the agent hosts it — its registration and its route, over the agent's own signing
// keys, the accounts service it verifies with and the Redis it hears revocations on — on a real port,
// so a server's tunnel crosses a real socket and a restart is a real one.
//
// Beside the relay, what its back-calls reach: the agent's real exec bridge (over Bridge, which a
// test mints calls on), and stand-ins for topic minting and the shared Lemonade that record what
// reached them, since the gateway asks the agent's own routes where the agent listens and Lemonade
// is pointed here too.
internal sealed class RelayHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private bool _keepsPort;

    private RelayHost(WebApplication app, int port, VfsBridge bridge, ConcurrentQueue<ReachedTarget> reached, bool secure)
    {
        _app = app;
        Port = port;
        Bridge = bridge;
        Reached = reached;
        _scheme = secure ? "wss" : "ws";
    }

    private readonly string _scheme;

    public int Port { get; }

    public VfsBridge Bridge { get; }

    // Every request the stand-in targets answered, with the headers that reached them.
    public ConcurrentQueue<ReachedTarget> Reached { get; }

    public string Hub => $"{_scheme}://localhost:{Port}{TunnelProtocol.Path}";

    // Where the proxy sends what it routes to the agent.
    public string Address => $"http://localhost:{Port}";

    // The same, for a server in a container the suite started, listening on every address.
    public string HubFromContainers => $"ws://host.docker.internal:{Port}{TunnelProtocol.Path}";

    public TunnelRegistry Registry => _app.Services.GetRequiredService<TunnelRegistry>();

    public IOwnServers OwnServers => _app.Services.GetRequiredService<IOwnServers>();

    // The relay's outposts, which the host runs as it runs the relay: recording each opening and
    // closing on the host's metrics.
    public TunnelledOutposts Outposts => _app.Services.GetRequiredService<TunnelledOutposts>();

    public IOwnChannelServers ChannelServers => _app.Services.GetRequiredService<IOwnChannelServers>();

    public static async Task<RelayHost> StartAsync(
        AccountsServer accounts, string agentCredential, string redis, SigningKeyStore keys,
        IMetricsPublisher metrics, int? port = null, IPAddress? on = null,
        IReadOnlyDictionary<string, string>? sharedServers = null,
        // Served over TLS with this certificate and its chain, as the proxy serves the tunnel's route:
        // a hub the servers reach at wss://.
        HubCertificate? certificate = null,
        // Where the relay's logs go besides the console, for a test reading what an operator would see.
        ILoggerProvider? logs = null,
        // What the shared Lemonade's stand-in does with a request instead of answering it at once.
        Func<HttpContext, Task>? audio = null,
        TunnelSettings? tunnel = null,
        // What the relay's tunnels wait by.
        TimeProvider? clock = null,
        // Stands between the relay and the accounts service's verdict: handed the asking, it says what
        // the relay is answered, and when.
        Func<Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>? verdict = null)
    {
        var bridge = new VfsBridge(TimeProvider.System, new VfsBridgeSettings());
        var reached = new ConcurrentQueue<ReachedTarget>();

        // Its port is known as it is built: the shared Lemonade's stand-in is this host itself, named in the
        // back-call settings before it listens.
        WebApplication Build(int listening)
        {
            var builder = WebApplication.CreateBuilder();
            if (logs is not null)
            {
                // Every level, whatever the host is set to: which to keep is the provider's to say.
                builder.Logging.AddProvider(logs).AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
            }

            builder.WebHost.UseKestrel(options => options.Listen(on ?? IPAddress.Loopback, listening, listen =>
            {
                if (certificate is not null)
                {
                    listen.UseHttps(new HttpsConnectionAdapterOptions
                    {
                        ServerCertificate = certificate.Leaf,
                        ServerCertificateChain = certificate.Chain
                    });
                }
            }));
            if (clock is not null)
            {
                builder.Services.AddKeyedSingleton(TunnelRelay.ClockKey, clock);
            }

            builder.Services
                .AddSingleton(keys)
                .AddSingleton(metrics)
                .AddSingleton<IVfsBridge>(bridge)
                // The deployment's own servers' credentials, as the agent holds them to dial each: the ones
                // a shared server presents to the relay's endpoint.
                .AddSingleton(new McpCredentials(sharedServers ?? new Dictionary<string, string>()))
                .AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redis))
                .AddTunnelRelay(
                    tunnel ?? new TunnelSettings(),
                    new AccountsClientConfig { BaseUrl = accounts.Address.ToString() },
                    agentCredential,
                    new BackCallSettings { LemonadeUrl = $"http://127.0.0.1:{listening}" });
            if (verdict is not null)
            {
                builder.Services.AddHttpClient(TunnelCredentialClient.ClientName)
                    .AddHttpMessageHandler(() => new Verdicts(verdict));
            }

            var app = builder.Build();
            app.UseWebSockets();
            app.MapTunnel();
            app.MapConnectedServers(agentCredential);
            app.MapBrowsePages();
            app.MapRelayedCalls();
            app.MapVfsBridge();
            app.MapPost(TopicMinting.Path, (HttpContext http) =>
            {
                reached.Enqueue(ReachedTarget.Of(http));
                return Results.Json(new TopicMinted("topic-1", "conversation-1"));
            });
            app.MapPost("/v1/audio/{verb}", async (HttpContext http) =>
            {
                reached.Enqueue(ReachedTarget.Of(http));
                if (audio is not null)
                {
                    await audio(http);
                }

                return http.Response.HasStarted ? Results.Empty : Results.Text("spoken");
            });
            return app;
        }

        // A port it is given is one somebody was told before it started (a restart's servers redial it, an
        // accounts service asks the agent there): started on it once, and a lost bind is the caller's to retry.
        var (listening, started) = port is { } restarted
            ? (restarted, await TestPort.StartedAsync(Build(restarted)))
            : await TestPort.StartWebAsync(Build);
        return new RelayHost(started, listening, bridge, reached, certificate is not null);
    }

    private sealed class Verdicts(Func<Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>> verdict)
        : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            verdict(() => base.SendAsync(request, ct));
    }

    // A restart must come back on the same port, so this stop keeps the number out of the pool for
    // the relay started on it next, which gives it back when it is disposed.
    public async Task<int> StopKeepingItsPortAsync()
    {
        _keepsPort = true;
        await DisposeAsync();
        return Port;
    }

    // Once, whoever asks first: a test that stops the relay itself leaves it stopped for its class.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
        if (!_keepsPort)
        {
            TestPort.Release(Port);
        }
    }

    private int _disposed;

}

// A server built on the hosting library and told only a hub, a credential and its name: a real host
// on loopback, which opens its tunnel by itself and is reached through it. Its /mcp listener is on
// a port nothing dials.
internal sealed class TunnelledServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly IReadOnlyDictionary<string, int> _backCalls;
    private readonly IReadOnlyDictionary<string, int> _listeners;
    private int _disposed;

    private TunnelledServer(
        WebApplication app, IReadOnlyDictionary<string, int> backCalls, IReadOnlyDictionary<string, int> listeners) =>
        (_app, _backCalls, _listeners) = (app, backCalls, listeners);

    // Whether the relay has admitted its tunnel as far as the server knows: its back-calls go out.
    public bool IsAdmitted => _app.Services.GetRequiredService<Mcp.Hosting.Tunnel.TunnelLink>().IsAdmitted;

    // The loopback port its back-call under this tag is made at.
    public int BackCall(string tag) => _backCalls[tag];

    // The loopback port its listener under this tag answers on.
    public int Listener(string tag) => _listeners[tag];

    internal sealed record Settings(McpGateSettings Mcp) : IMcpHostSettings;

    // `backCalls` are the back-calls the server makes, each at a loopback port of its own (BackCall);
    // `hubAuthority` a certificate authority's PEM file the hub's certificate may chain to.
    // `delegations`, a store it keeps delegations in, as Home Assistant's server keeps its watches'.
    // Its ports are drawn as it starts (TestPort.StartAsync), and it starts on others when one was taken.
    public static Task<TunnelledServer> StartAsync(
        string hub, string credential, string serverName, IReadOnlyCollection<string>? backCalls = null,
        string hubAuthority = "", IDelegationStore? delegations = null,
        // Listeners beside /mcp's, each on a loopback port of its own (Listener) the relay reaches under its
        // tag, answering the routes `routes` maps.
        IReadOnlyCollection<string>? listeners = null, Action<WebApplication>? routes = null,
        // Listeners the relay reaches under their tags that are not this host's: a socket of the test's.
        IReadOnlyDictionary<string, int>? elsewhere = null,
        Func<TunnelSettings, TunnelSettings>? tunnel = null,
        // What its tunnel's waits are told by.
        TimeProvider? clock = null,
        // Where its logs go besides the console.
        ILoggerProvider? logs = null,
        // What else it serves.
        Action<IMcpServerBuilder>? mcp = null) =>
        TestPort.StartAsync(async draw =>
        {
            var backCallPorts = (backCalls ?? []).ToDictionary(tag => tag, _ => draw());
            var listenerPorts = (listeners ?? []).ToDictionary(tag => tag, _ => draw());
            var builder = WebApplication.CreateBuilder();
            if (logs is not null)
            {
                // Every level, whatever the host is set to: which to keep is the provider's to say.
                builder.Logging.AddProvider(logs).AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
            }

            if (clock is not null)
            {
                builder.Services.AddKeyedSingleton(TunnelClient.ClockKey, clock);
            }

            builder.WebHost.UseKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0);
                foreach (var port in listenerPorts.Values)
                {
                    options.Listen(IPAddress.Loopback, port);
                }
            });
            foreach (var (tag, port) in listenerPorts.Concat(elsewhere ?? new Dictionary<string, int>()))
            {
                builder.Services.AddTunnelListener(tag, port);
            }

            var server = builder.Services
                .AddToolServer(new Settings(new McpGateSettings
                {
                    Tunnel = (tunnel ?? (settings => settings))(Quick(hub, credential, serverName) with
                    {
                        BackCalls = backCallPorts,
                        HubCertificateAuthority = hubAuthority
                    })
                }))
                .WithTools<CallTokenGateTests.WhoTools>()
                .WithTools<WaitTools>()
                .WithTools<HeldTools>();
            mcp?.Invoke(server);
            if (delegations is not null)
            {
                builder.Services.AddSingleton(delegations);
                server.WithTools<DelegationStoreTools>();
            }

            var app = builder.Build();
            app.MapMcp("/mcp");
            routes?.Invoke(app);
            return new TunnelledServer(await TestPort.StartedAsync(app), backCallPorts, listenerPorts);
        });

    // Quick to come back, so a test waits on the reconnect rather than the schedule.
    public static TunnelSettings Quick(string hub, string credential, string serverName) => new()
    {
        Hub = hub,
        Credential = credential,
        ServerName = serverName,
        ReconnectAfter = TimeSpan.FromMilliseconds(50),
        ReconnectAtMost = TimeSpan.FromMilliseconds(200)
    };

    // Once, however often asked: a test stops its server partway through, and `await using` stops it
    // when the test fails before that. One left running redials its relay's port, which the next
    // test's relay may have been given, and is the first thing that relay refuses.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _backCalls.Values.Concat(_listeners.Values).ToList().ForEach(TestPort.Release);
        }
    }

    // A call that stays in flight until its caller gives up, so a test can drop the tunnel under it.
    // Each call names itself, so a test knows its own call has reached the server.
    [McpServerToolType]
    public sealed class WaitTools
    {
        private static readonly ConcurrentDictionary<string, bool> _waiting = new();
        private static readonly ConcurrentDictionary<string, bool> _cancelled = new();

        public static bool IsWaiting(string call) => _waiting.ContainsKey(call);

        // The server's own token for the call fired: the caller's cancel reached the tool.
        public static bool WasCancelled(string call) => _cancelled.ContainsKey(call);

        // A mount's operations, held open the same way, the path naming the call.
        [McpServerTool(Name = "fs_exec")]
        [Description("Waits until the call is cancelled.")]
        public static Task<string> Exec(string path, CancellationToken ct) => Wait(path, ct);

        [McpServerTool(Name = "fs_info")]
        [Description("Waits until the call is cancelled.")]
        public static Task<string> Info(string path, CancellationToken ct) => Wait(path, ct);

        [McpServerTool(Name = "wait")]
        [Description("Waits until the call is cancelled.")]
        public static async Task<string> Wait(string call, CancellationToken ct)
        {
            _waiting[call] = true;
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                _cancelled[call] = true;
                throw;
            }

            return call;
        }
    }
}

// A call that runs until the test lets it finish, and is counted each time it is run: what shows that a
// call went on through a drop, rather than being made again.
[McpServerToolType]
internal sealed class HeldTools
{
    private static readonly ConcurrentDictionary<string, int> _runs = new();
    private static readonly ConcurrentDictionary<string, bool> _cancelled = new();
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> _released = new();

    public static int Runs(string call) => _runs.GetValueOrDefault(call);

    public static bool WasCancelled(string call) => _cancelled.ContainsKey(call);

    public static void Release(string call) => Released(call).TrySetResult();

    [McpServerTool(Name = "held")]
    [Description("Runs until it is let finish.")]
    public static async Task<string> Held(string call, CancellationToken ct)
    {
        _runs.AddOrUpdate(call, 1, (_, runs) => runs + 1);
        try
        {
            await Released(call).Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            _cancelled[call] = true;
            throw;
        }

        return $"finished {call}";
    }

    private static TaskCompletionSource Released(string call) =>
        _released.GetOrAdd(call, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

// A channel server built on the hosting library and told only a hub, a credential and its name, as a
// household's dual-role server is: its notifications are raised through its own emitter, and every
// reply chunk the agent sends back through the tunnel is kept for the test to read.
internal sealed class TunnelledChannelServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TunnelledChannelServer(WebApplication app) => _app = app;

    private sealed record Settings(McpGateSettings Mcp) : IMcpHostSettings;

    public ChannelNotificationEmitter Emitter => _app.Services.GetRequiredService<ChannelNotificationEmitter>();

    public IReadOnlyCollection<string> Replies => _app.Services.GetRequiredService<ReceivedReplies>().Contents;

    // The agents the agent last registered here, by id and name.
    public IReadOnlyList<(string Id, string Name)> Agents => _app.Services.GetRequiredService<ReceivedReplies>().Agents;

    // The conversations the agent asked this server to create or attach to, by the id it handed.
    public IReadOnlyCollection<string?> Created => _app.Services.GetRequiredService<ReceivedReplies>().CreatedConversations;

    // Whether the relay has admitted its tunnel as far as the server knows.
    public bool IsAdmitted => _app.Services.GetRequiredService<Mcp.Hosting.Tunnel.TunnelLink>().IsAdmitted;

    // `mcp` is what else it serves.
    public static async Task<TunnelledChannelServer> StartAsync(
        string hub, string credential, string serverName, Action<IMcpServerBuilder>? mcp = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<ReceivedReplies>();
        var server = builder.Services
            .AddToolServer(new Settings(new McpGateSettings { Tunnel = TunnelledServer.Quick(hub, credential, serverName) }))
            .AddChannelServer(DeliveryPolicy.Broadcast)
            .WithTools<ReplyTools>();
        mcp?.Invoke(server);
        var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return new TunnelledChannelServer(app);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    internal sealed class ReceivedReplies
    {
        private readonly ConcurrentQueue<string> _contents = new();
        private readonly ConcurrentQueue<string?> _created = new();

        public IReadOnlyCollection<string> Contents => _contents;

        public IReadOnlyCollection<string?> CreatedConversations => _created;

        public void Add(string content) => _contents.Enqueue(content);

        public void Create(string? existing) => _created.Enqueue(existing);

        private volatile IReadOnlyList<(string Id, string Name)> _agents = [];

        public IReadOnlyList<(string Id, string Name)> Agents => _agents;

        public void Register(IReadOnlyList<(string Id, string Name)> agents) => _agents = agents;
    }

    [McpServerToolType]
    internal sealed class ReplyTools(ReceivedReplies replies)
    {
        [McpServerTool(Name = ChannelProtocol.SendReplyTool)]
        public string SendReply(
            string conversationId, string content, ReplyContentType contentType, bool isComplete, string? messageId,
            string? turnKey = null, bool? agentInitiated = null)
        {
            replies.Add(content);
            return "ok";
        }

        [McpServerTool(Name = ChannelProtocol.RegisterAgentsTool)]
        public string RegisterAgents(System.Text.Json.JsonElement agents)
        {
            replies.Register([
                .. agents.EnumerateArray().Select(a => (a.GetProperty("id").GetString()!, a.GetProperty("name").GetString()!))
            ]);
            return "ok";
        }

        // An attach-only channel's answer: the id it was handed, or one of its own.
        [McpServerTool(Name = ChannelProtocol.CreateConversationTool)]
        public string CreateConversation(
            string agentId, string topicName, string sender, string? initialPrompt = null, string? address = null,
            string? existingConversationId = null, System.Text.Json.JsonElement? principal = null, bool group = false)
        {
            replies.Create(existingConversationId);
            return existingConversationId ?? $"minted-{Guid.NewGuid():N}";
        }
    }
}

// A listener of a tunnelled server's that is no HTTP: whatever a connection sends comes straight back,
// for as long as it is open.
internal sealed class EchoListener : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private int _open;

    // How many connections it has open.
    public int Open => Volatile.Read(ref _open);

    public EchoListener()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = EchoAsync(await _listener.AcceptTcpClientAsync(_stopping.Token));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task EchoAsync(TcpClient connection)
    {
        Interlocked.Increment(ref _open);
        using (connection)
        {
            try
            {
                await connection.GetStream().CopyToAsync(connection.GetStream(), _stopping.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
            }
        }

        Interlocked.Decrement(ref _open);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stopping.Dispose();
    }
}

// A request one of the relay host's stand-in targets answered: where it went and who it said asked.
internal sealed record ReachedTarget(string Path, string? Household, string? Server, string? Authorization)
{
    public static ReachedTarget Of(HttpContext http) => new(
        http.Request.Path.Value ?? "",
        http.Request.Headers[BackCallProtocol.HouseholdHeader].SingleOrDefault(),
        http.Request.Headers[BackCallProtocol.ServerHeader].SingleOrDefault(),
        http.Request.Headers.Authorization.SingleOrDefault());
}
// A certificate authority of a test's own, shaped as a local stack's proxy has one (Caddy's `tls
// internal`): a root, written as a PEM file a server can be told of, and an intermediate under it that
// issues each host's certificate, which the hub serves with the intermediate beside it. The root alone
// is what a server is told of, so a check that builds the chain from the leaf and the root alone fails
// here as it fails against Caddy.
internal sealed class LocalAuthority : IDisposable
{
    private readonly X509Certificate2 _root;
    private readonly X509Certificate2 _intermediate;

    private LocalAuthority(X509Certificate2 root, X509Certificate2 intermediate, string file)
    {
        _root = root;
        _intermediate = intermediate;
        CertificateFile = file;
    }

    public string CertificateFile { get; }

    public static LocalAuthority Create()
    {
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var root = AuthorityRequest("CN=Ziggurat Test Local Authority Root", rootKey, pathLength: 1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var intermediateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = AuthorityRequest("CN=Ziggurat Test Local Authority Intermediate", intermediateKey, pathLength: 0);
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        // From when its issuer is valid, never from the time now: one that began sooner is refused, and the
        // machine's clock may have been set back a second or two since the issuer was made.
        using var signed = request.Create(
            root, root.NotBefore, DateTimeOffset.UtcNow.AddDays(29), RandomNumberGenerator.GetBytes(16));
        var intermediate = signed.CopyWithPrivateKey(intermediateKey);
        var file = Path.Combine(Path.GetTempPath(), $"local-authority-{Guid.NewGuid():N}.crt");
        File.WriteAllText(file, root.ExportCertificatePem());
        return new LocalAuthority(root, intermediate, file);
    }

    private static CertificateRequest AuthorityRequest(string name, ECDsa key, int pathLength)
    {
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, pathLength, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign
            | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request;
    }

    // A server certificate for `host`, signed by this authority's intermediate, with its private key
    // and the chain the hub serves beside it.
    public HubCertificate Issue(string host)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            $"CN={host}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_intermediate, true, false));
        using var issued = request.Create(
            _intermediate, _intermediate.NotBefore, DateTimeOffset.UtcNow.AddDays(28),
            RandomNumberGenerator.GetBytes(16));
        using var withKey = issued.CopyWithPrivateKey(key);
        // Through PKCS#12, so the key is one Kestrel's TLS can use on every platform.
        return new HubCertificate(
            X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null),
            [X509CertificateLoader.LoadCertificate(_intermediate.RawData)]);
    }

    public void Dispose()
    {
        _root.Dispose();
        _intermediate.Dispose();
        File.Delete(CertificateFile);
    }
}

// What a hub serves: its own certificate, and the intermediates between it and the root.
internal sealed record HubCertificate(X509Certificate2 Leaf, X509Certificate2Collection Chain) : IDisposable
{
    public void Dispose()
    {
        Leaf.Dispose();
        Chain.ToList().ForEach(c => c.Dispose());
    }
}