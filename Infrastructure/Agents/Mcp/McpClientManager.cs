using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Prompts;
using Domain.Security;
using Domain.Security.Signing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Polly;

namespace Infrastructure.Agents.Mcp;

internal sealed class McpClientManager : IAsyncDisposable
{
    // One server as a build reached it, with the words it serves.
    private sealed record Reached(DialledServer Server, PromptSection[] Prompts, PromptSkill[] Skills);

    // A server on a tunnel that a build could not reach. Whether its tunnel had dropped or closed, so
    // that it was never there to be reached, or it was there and did not answer.
    internal sealed record LeftOutServer(ServerAddress Server, bool Dropped);

    // A tool server is dialled on the way into a session, so a server that is down is paid for by
    // the turn waiting behind it. The SDK's default is a minute; the retry below cannot shorten
    // that, because a handshake that times out is not the HttpRequestException it handles. The
    // handshake is one round trip against a server that has already accepted the connection, so a
    // server that is answering needs a fraction of this. Same bound, same reasoning, as the channel
    // connection's own dial.
    internal static TimeSpan ShippedInitializationTimeout { get; } = TimeSpan.FromSeconds(10);
    internal static TimeSpan InitializationTimeout { get; set; } = ShippedInitializationTimeout;

    // The servers whose dial produced a client, in the order their endpoints were given. An outpost
    // whose dial was dropped is named absent by these, never by its mount name, which a configured
    // mount can coincidentally hold — the server its tunnel was admitted as is the one thing that is
    // the machine's own.
    public IReadOnlyList<DialledServer> DialledServers { get; }

    // The servers on tunnels that this build went without.
    public IReadOnlyList<LeftOutServer> LeftOut { get; }

    public IReadOnlyList<McpClient> Clients => [.. DialledServers.Select(s => s.Client)];

    public IReadOnlyList<AITool> Tools { get; }
    public IReadOnlyList<PromptSection> Prompts { get; }

    // The skills the dialled servers ship, bound to their declarations. Read beside the prompts,
    // through the same cache, from every server that publishes an index.
    public IReadOnlyList<PromptSkill> Skills { get; }

    private bool _isDisposed;

    private McpClientManager(
        IReadOnlyList<DialledServer> dialledServers,
        IReadOnlyList<LeftOutServer> leftOut,
        IReadOnlyList<AITool> tools,
        IReadOnlyList<PromptSection> prompts,
        IReadOnlyList<PromptSkill> skills)
    {
        DialledServers = dialledServers;
        LeftOut = leftOut;
        Tools = tools;
        Prompts = prompts;
        Skills = skills;
    }

    public static async Task<McpClientManager> CreateAsync(
        string name,
        string? userId,
        string description,
        IReadOnlyList<McpServerEndpoint> endpoints,
        McpClientHandlers handlers,
        McpPromptCache? promptCache = null,
        ILogger? logger = null,
        IReadImageStore? readImageStore = null,
        CallTokens? callTokens = null,
        CancellationToken ct = default,
        // False for a build that mounts nothing, which then asks nobody what they serve.
        bool mounts = true,
        TimeSpan? initializationTimeout = null)
    {
        var leftOut = new ConcurrentBag<LeftOutServer>();
        var asked = await Task.WhenAll(endpoints.Select(endpoint =>
            ReachAsync(name, description, endpoint, handlers, promptCache, callTokens, mounts, leftOut, logger,
                initializationTimeout ?? InitializationTimeout, ct)));

        // In the order their endpoints were given, whichever answered first.
        var reached = asked.OfType<Reached>().ToList();
        List<DialledServer> servers = [.. reached.Select(r => r.Server)];
        PromptSection[] prompts =
        [
            .. userId is null
                ? Array.Empty<PromptSection>()
                : [PromptManifest.Bind(PromptManifest.UserContext, UserContextPrompt.Build(userId))],
            .. reached.SelectMany(r => r.Prompts).Where(p => !string.IsNullOrWhiteSpace(p.Text))
        ];
        return new McpClientManager(
            servers, [.. leftOut], Qualified(servers, readImageStore), prompts, [.. reached.SelectMany(r => r.Skills)]);
    }

    // Everything a build asks of one server, from its dial to the last of what it serves. Null for a
    // server the build goes without.
    //
    // A server on a tunnel that drops or closes anywhere in this is left out whole: half of one would be
    // tools with no mounts, or a mount whose tool is missing. It is given up as soon as its tunnel is
    // known to have dropped, since a person is waiting on the build and nobody knows when, or whether,
    // the server will be back. One that fails while its connection is there is no such thing, and what
    // happens then is its origin's to say (DialAsync).
    private static async Task<Reached?> ReachAsync(
        string name,
        string description,
        McpServerEndpoint endpoint,
        McpClientHandlers handlers,
        McpPromptCache? promptCache,
        CallTokens? callTokens,
        bool mounts,
        ConcurrentBag<LeftOutServer> leftOut,
        ILogger? logger,
        TimeSpan initializationTimeout,
        CancellationToken ct)
    {
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(ct, endpoint.Offline);
        var dropped = endpoint.Opening?.DroppedAsync(asking.Token) ?? Task.Delay(Timeout.Infinite, asking.Token);
        McpClient? client = null;

        // Asked of the tunnel, not of `asking`, which is cancelled a moment after it went.
        bool went() => endpoint.Through is not null && !ct.IsCancellationRequested
                       && (dropped.IsCompleted || endpoint.Offline.IsCancellationRequested
                           || endpoint.Opening is { IsConnected: false });

        try
        {
            var reaching = reachAllAsync();
            if (await Task.WhenAny(reaching, dropped) != reaching)
            {
                await asking.CancelAsync();
            }

            var reached = await reaching;
            if (reached is null)
            {
                leftOut.Add(new LeftOutServer(ServerOf(endpoint), Dropped: false));
            }

            return reached;
        }
        catch (Exception ex) when (went())
        {
            logger?.LogWarning(ex,
                "The connection to {Endpoint} went while its session was being built, so its tools are absent this turn",
                endpoint.Address);
            leftOut.Add(new LeftOutServer(ServerOf(endpoint), Dropped: true));
            if (client is not null)
            {
                await client.DisposeAsync();
            }

            return null;
        }
        finally
        {
            // Also what ends the wait for a drop that never came.
            await asking.CancelAsync();
        }

        async Task<Reached?> reachAllAsync()
        {
            client = await DialAsync(name, description, endpoint, handlers, callTokens, logger, initializationTimeout, asking.Token, ct);
            if (client is null)
            {
                return null;
            }

            var server = ServerOf(endpoint);
            var tools = client.ListToolsAsync(cancellationToken: asking.Token).AsTask();
            var prompts = LoadPrompts(client, server, promptCache, asking.Token);
            var skills = LoadSkills(client, server, promptCache, logger, asking.Token);
            var served = mounts
                ? McpFileSystemDiscovery.DescribeAsync(client, logger, asking.Token)
                : Task.FromResult<IReadOnlyList<MountDescription>>([]);
            await Task.WhenAll(tools, prompts, skills, served);

            // What each of these makes of a failure is its own: a skill or a mount that could not be
            // read is only left out. Where the tunnel went under them, that is the server.
            if (went())
            {
                throw new IOException("the connection went before everything was answered");
            }

            return new Reached(
                new DialledServer(
                    client, server, [.. await tools], await served,
                    endpoint.Origin is McpEndpointOrigin.Dynamic, ServerLink.To(endpoint)),
                await prompts,
                await skills);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        foreach (var server in DialledServers)
        {
            await server.Client.DisposeAsync();
        }
    }

    // Two rules, decided by the endpoint's origin and by nothing else. A configured endpoint is a
    // container in the deployment: it is retried and then, if it will not answer, it fails the
    // session. A dynamic one is an outpost — a machine whose tunnel is open — and its being
    // unreachable is normal — it is dialled once, logged and dropped, and its mount is simply absent for this
    // session. The temptation to unify these will recur; they are one implementation of two
    // different meanings of "not reachable", and the reasoning is recorded in
    // docs/adr/0027-static-endpoints-fail-dynamic-ones-are-dropped.md. A household server on its
    // tunnel is the one exception, recorded in .claude/rules/own-servers.md: it is left out when its tunnel
    // has dropped or closed (ReachAsync), because a machine at home being off is not the deployment being
    // broken. Failing any other way, it is a configured endpoint that will not answer.
    //
    // A dynamic endpoint is dialled once rather than retried because the retry sleeps two, four and
    // eight seconds before giving up, and a laptop with its lid shut would charge that to every
    // session build, on the path a person is waiting on.
    //
    // `asking` ends with the server's tunnel as well as with the build, whose own token is `ct`.
    private static async Task<McpClient?> DialAsync(
        string name,
        string description,
        McpServerEndpoint endpoint,
        McpClientHandlers handlers,
        CallTokens? callTokens,
        ILogger? logger,
        TimeSpan initializationTimeout,
        CancellationToken asking,
        CancellationToken ct)
    {
        var retryPolicy = Policy
            .Handle<HttpRequestException>()
            .WaitAndRetryAsync(3, attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)));

        Task<McpClient> dial() => McpClient.CreateAsync(
            TransportFor(endpoint, callTokens),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = name, Description = description, Version = "1.0.0" },
                Handlers = handlers,
                InitializationTimeout = initializationTimeout
            },
            cancellationToken: asking);

        if (endpoint.Origin is McpEndpointOrigin.Configured)
        {
            // A household server's tunnel is dialled once: an opening that failed its handshake with its
            // connection there will not answer a moment later, and one whose connection is not there is
            // not waited for.
            return endpoint.Through is not null ? await dial() : await retryPolicy.ExecuteAsync(dial);
        }

        try
        {
            return await dial();
        }
        catch (Exception ex) when (!asking.IsCancellationRequested && !ct.IsCancellationRequested
                                   && endpoint.Opening is null or { IsConnected: true })
        {
            // The address is what names the machine: the server its tunnel was admitted as,
            // and the only thing here that identifies which one went away.
            logger?.LogWarning(ex,
                "The outpost at {Endpoint} could not be dialled, so its mount is absent for this "
                + "session; the next session build asks for the household's outposts again",
                endpoint.Address);
            return null;
        }
    }

    // Every server the agent dials is handed its call token on every tool call, outposts included,
    // and every one checks it — an outpost against the keys its tunnel delivered. A
    // manager built without tokens — a probe of what a server offers, which calls nothing — sends
    // none, and a gated server refuses its tool calls.
    // The one way the agent's processes talk to a server an endpoint names: its transport — the
    // endpoint's own credential, or its tunnel's client — signing every call for the server it reaches.
    // The agent's sessions, its channel connections and its key commands (McpEndpointTransport) all
    // dial through it.
    internal static IClientTransport TransportFor(McpServerEndpoint endpoint, CallTokens? callTokens) =>
        Signed(TransportOf(endpoint), ServerOf(endpoint), callTokens);

    internal static IClientTransport Signed(IClientTransport transport, ServerAddress server, CallTokens? callTokens) =>
        callTokens is null ? transport : new SigningClientTransport(transport, callTokens, TokenAudiences.CallTo(server));

    private static AITool[] Qualified(IEnumerable<DialledServer> servers, IReadImageStore? readImageStore) =>
    [
        .. servers
            .SelectMany(s => s.Tools.Select(t =>
                new QualifiedMcpTool(s.Server.Qualifier, t, readImageStore, s.Link)))
            .Select(t => t.WithProgress(new Progress<ProgressNotificationValue>()))
    ];

    // A household's server reached through its tunnel is sent over the tunnel's own client, which
    // presents the tunnel's credential; everything else is dialled at its URL.
    internal static HttpClientTransport TransportOf(McpServerEndpoint endpoint)
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri(endpoint.Address),
            // Presented on every request to a dialled server: its own credential. A server
            // reached through its tunnel is presented the tunnel's by the tunnel's client.
            AdditionalHeaders = endpoint.Secret is { } secret
                ? new Dictionary<string, string> { ["Authorization"] = SharedSecret.Header(secret) }
                : null
        };
        return endpoint.Through is { } through
            ? new HttpClientTransport(options, through, ownsHttpClient: false)
            : new HttpClientTransport(options, DialledHttpClient(), ownsHttpClient: true);
    }

    // A call lasts as long as its caller's token lets it, never HttpClient's own 100 s: an approval
    // waits on a person, and that default refused every one nobody answered within it. The tunnel's
    // client is unbounded the same way (OpenTunnel).
    internal static HttpClient DialledHttpClient() => new() { Timeout = Timeout.InfiniteTimeSpan };

    // Read only once the endpoint's URL has been taken apart for its dial, which is what refuses one
    // that is not a URL — or a household's server nobody resolved.
    internal static ServerAddress ServerOf(McpServerEndpoint endpoint) =>
        endpoint.Server
        ?? throw new UriFormatException(endpoint.NamesOwnServer
            ? $"The household server '{endpoint.Address}' was never resolved to its tunnel"
            : $"The MCP endpoint '{endpoint.Address}' is not an absolute URL");

    private static Task<PromptSection[]> LoadPrompts(
        McpClient client, ServerAddress server, McpPromptCache? promptCache, CancellationToken ct) =>
        client.ServerCapabilities.Prompts is null ? Task.FromResult<PromptSection[]>([])
        : promptCache is null ? FetchPromptsAsync(client, ct)
        : promptCache.GetOrFetchAsync(server.CacheKey, ctk => FetchPromptsAsync(client, ctk), ct);

    // Every server that publishes resources may publish a skills index; one that does not ships no
    // skills. Outposts come through here like any other server, and bind under the undeclared
    // budgets like their prompts do.
    private static Task<PromptSkill[]> LoadSkills(
        McpClient client, ServerAddress server, McpPromptCache? promptCache, ILogger? logger, CancellationToken ct) =>
        client.ServerCapabilities.Resources is null
            ? Task.FromResult<PromptSkill[]>([])
            : ReadSkillsAsync(client, server, promptCache, logger, ct);

    // The swallow sits here rather than in the reader: a server whose skills could not be read
    // ships none this session and the session still builds, but the failure reaches the cache
    // first, so nothing stores an empty list as though the server had answered with one.
    private static async Task<PromptSkill[]> ReadSkillsAsync(
        McpClient client, ServerAddress server, McpPromptCache? promptCache, ILogger? logger, CancellationToken ct)
    {
        try
        {
            return promptCache is null
                ? await McpSkillReader.ReadAsync(client, logger, ct)
                : await promptCache.GetOrFetchAsync(
                    server.CacheKey + ":skills", ctk => McpSkillReader.ReadAsync(client, logger, ctk), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "The skills of {Server} could not be read, so none of them are offered",
                client.ServerInfo?.Name);
            return [];
        }
    }

    // The name travels with the text. A server's prompt is words this repo did not write, so its
    // name is the only handle the manifest has on it: what it may cost, where it is read and what
    // it is for are declared against that name, and a prompt that arrives under a name nobody
    // declared is reported rather than silently budgeted.
    private static async Task<PromptSection[]> FetchPromptsAsync(McpClient client, CancellationToken ct)
    {
        var list = await client.ListPromptsAsync(cancellationToken: ct);
        return await Task.WhenAll(list.Select(async p =>
        {
            var result = await client.GetPromptAsync(p.Name, cancellationToken: ct);
            var text = string.Join("\n", result.Messages
                .Select(m => m.Content)
                .OfType<TextContentBlock>()
                .Select(t => t.Text));
            return PromptManifest.Bind(p.Name, text);
        }));
    }
}