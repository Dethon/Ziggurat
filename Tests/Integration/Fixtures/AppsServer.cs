using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Accounts.Sessions;
using Accounts.Settings;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Channels;
using McpServerApps.Checks;
using McpServerApps.Modules;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Fixtures;

// The apps server booted through its shipped module, on a volume of its own, its households'
// agent names answered without an accounts service. One per test: what /apps lists is every app in
// the volume, so a sibling's apps would answer for this test's.
public sealed class AppsServer : IAsyncDisposable
{
    public const string AppsDomain = "apps.test";

    // Never disposed: its Node process ends with the run's.
    private static readonly CheckDriver _checkDriver = new();

    // Two people of one household, who keep their own apps, and one of another.
    public static readonly Account Her = new("household-home", "user-her");
    public static readonly Account Him = new("household-home", "user-him");
    public static readonly Account Neighbour = new("household-next-door", "user-neighbour");

    // The agents every household runs, as the accounts service's agent-names view lists them.
    public static readonly IReadOnlyList<HouseholdAgentName> HouseholdAgents =
        [new("jonas", "Jonas", Model: JonasModel), new("sugary", "Sugary")];

    // The model the household runs jonas on, which no deployment's patchable models need name.
    public const string JonasModel = "deepseek/deepseek-v4.1-flash";

    private readonly WebApplication _app;
    private readonly McpClient _client;
    private readonly HttpClient _browser = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly List<McpChannelConnection> _agents = [];

    private AppsServer(
        WebApplication app, McpClient client, AppsSettings settings, StandInSpaces spaces,
        StandInSection<AppAsksSection> appAsks, StandInSection<AppStorageSection> storage, StandInAppsFeature feature,
        StandInAgentNames agentNames)
    {
        _app = app;
        _client = client;
        Settings = settings;
        Spaces = spaces;
        AskCaps = appAsks;
        Storage = storage;
        Feature = feature;
        AgentNames = agentNames;
    }

    // The households' spaces as the accounts service's spaces view would answer them: which apps each
    // shares as an app space. A test sets them, or makes them unreadable.
    public StandInSpaces Spaces { get; }

    // The households' daily caps on their apps' asks as the accounts service's app asks view would answer
    // them: none set until a test sets them, or makes them unreadable.
    public StandInSection<AppAsksSection> AskCaps { get; }

    // The households' own storage limits on their apps as the accounts service's app storage view would
    // answer them: none set until a test sets them, or makes them unreadable.
    public StandInSection<AppStorageSection> Storage { get; }

    // Whether the households' apps feature is on as the accounts service's view would answer it: on until a
    // test says otherwise, or makes it unreadable.
    public StandInAppsFeature Feature { get; }

    // Whether the accounts service answers who the household's agents are; it does until a test says not.
    public StandInAgentNames AgentNames { get; }

    public AppsSettings Settings { get; }

    public string Endpoint => $"http://localhost:{Settings.Listeners.Mcp}/mcp";

    // Where the proxy hands app origins: the second listener, which answers by Host and serves no /mcp.
    public string PagesAddress => $"http://127.0.0.1:{Settings.Listeners.Pages}";

    // The MCP listener, where the deployment's own callers ask its listings.
    public string McpAddress => $"http://localhost:{Settings.Listeners.Mcp}";

    // The server's app sessions, which the app sign-in opens; a test may open its own.
    public AppSessions Sessions => _app.Services.GetRequiredService<AppSessions>();

    public BuiltAppStore Store => _app.Services.GetRequiredService<BuiltAppStore>();

    public IServiceProvider Services => _app.Services;

    // Where the fixture's sessionless navigations are sent to sign in, unless a test names its own
    // accounts service.
    public const string MainHost = "https://assistants.test";

    // The server's clock: the system's, unless a test hands it the accounts service's.
    public TimeProvider Clock => _app.Services.GetRequiredService<TimeProvider>();

    // services: registrations over the shipped ones, as a test needs them (another clock, an accounts
    // service's own keys).
    public static Task<AppsServer> StartAsync(
        Func<AppsSettings, AppsSettings>? configure = null, Action<IServiceCollection>? services = null) =>
        TestPort.StartAsync(draw => StartAsync(draw(), draw, configure, services));

    // On an MCP port another server was told of before this one started (the accounts service asks the listing
    // there), its other ports from `draw`: a group's (TestPort.StartAsync), whose to start again when a bind is lost.
    public static async Task<AppsServer> StartAsync(
        int mcpPort, Func<int> draw, Func<AppsSettings, AppsSettings>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var directory = ServerDirectory.New("apps");
        var spaces = new StandInSpaces();
        var appAsks = new StandInSection<AppAsksSection>();
        var storage = new StandInSection<AppStorageSection>();
        var feature = new StandInAppsFeature();
        var agentNames = new StandInAgentNames();
        Directory.CreateDirectory(directory);
        var configured = new AppsSettings
        {
            StoragePath = directory, AppsDomain = AppsDomain, Mcp = McpTestSecret.Gate, PublicBaseUrl = MainHost,
            Cdns = ["https://cdn.jsdelivr.net", "https://unpkg.com", "https://esm.sh"],
            // As shipped: the code takes no images until the file names their types.
            Asks = new AppAskSettings { ImageTypes = ["image/jpeg", "image/png", "image/webp", "image/gif"] },
            // The egress is bound only by a server whose checks' browser is given a proxy, which names this port.
            Listeners = new AppListeners { Mcp = mcpPort, Pages = draw(), Egress = draw() }
        };
        var settings = configure?.Invoke(configured) ?? configured;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, settings.Listeners.Mcp);
                options.Listen(IPAddress.Loopback, settings.Listeners.Pages);
            });
            builder.Services.ConfigureApps(settings);
            builder.Services.Replace(ServiceDescriptor.Singleton<IHouseholdConfiguration>(
                new EveryHouseholdIn(TimeZoneInfo.Utc, HouseholdAgents, spaces: spaces.Read, appAsks: appAsks.Read,
                    appStorage: storage.Read, appsFeature: feature.Read, agentNamesDown: () => agentNames.Down, paying: () => agentNames.Paying)));
            // The accounts service's test key, which a test's own accounts service signs with too.
            builder.Services.Replace(ServiceDescriptor.Singleton(sp => TestAssertions.Verifier(sp.GetRequiredService<TimeProvider>())));
            // One driver for every server of the run, as one serves every check of a server: a driver apiece was
            // sixty Node processes started for a browser each.
            builder.Services.Replace(ServiceDescriptor.Singleton(_checkDriver));
            services?.Invoke(builder.Services);
            var built = builder.Build();
            built.MapMcp("/mcp");
            var app = await TestPort.StartedAsync(built);
            await EgressListeningAsync(app);
            var client = await McpClient.CreateAsync(McpTestSecret.Transport($"http://localhost:{settings.Listeners.Mcp}/mcp"));
            return new AppsServer(app, client, settings, spaces, appAsks, storage, feature, agentNames);
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    // An accounts service and an apps server each told of the other, as compose wires them: the accounts
    // service asks the apps server's listing, so the apps server's MCP port is drawn first and the two are
    // started again on another when the apps server loses it. The apps server reads households'
    // configuration from it, on its clock.
    public static Task<(AccountsServer Accounts, AppsServer Apps)> StartWithAccountsAsync(RedisFixture redis) =>
        TestPort.StartAsync(async draw =>
        {
            var appsPort = draw();
            var accounts = await AccountsServer.StartAsync(s => s with
            {
                AppsDomain = AppsDomain,
                Signing = new SigningKeySettings { PrivateKey = TestSigningKeys.Accounts },
                Callers = new Dictionary<string, string> { ["mcp-apps"] = McpTestSecret.Gate.SharedSecret },
                Redis = new RedisSettings { ConnectionString = redis.ConnectionString },
                AppsUrl = $"http://localhost:{appsPort}"
            });
            try
            {
                var apps = await StartAsync(
                    appsPort, draw,
                    s => s with
                    {
                        PublicBaseUrl = accounts.Address.ToString().TrimEnd('/'),
                        Accounts = s.Accounts with { BaseUrl = accounts.Address.ToString() },
                        RedisConnectionString = redis.ConnectionString
                    },
                    services =>
                    {
                        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(accounts.Clock));
                        services.Replace(ServiceDescriptor.Singleton<IHouseholdConfiguration>(sp =>
                            new HouseholdConfigFromAccounts(sp.GetRequiredService<HouseholdConfigurationClient>())));
                    });
                return (accounts, apps);
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
        });

    // The egress binds in the background, so a port something else has fails the start only once it is waited
    // for here.
    private static async Task EgressListeningAsync(WebApplication app)
    {
        if (app.Services.GetServices<IHostedService>().OfType<CheckEgress>().SingleOrDefault() is not { } egress)
        {
            return;
        }

        try
        {
            await egress.Listening.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            await app.StopAsync();
            await app.DisposeAsync();
            throw;
        }
    }

    // The id a created app's note names, and the label its published origin and preview answer to.
    public static string IdIn(string note) => Regex.Match(note, @"\(id ([a-z0-9]{6})\)").Groups[1].Value;

    public string Published(string slug, string id) => $"{slug}-{id}.{Settings.AppsDomain}";

    public string Preview(string slug, string id) => $"{slug}-{id}{AppOrigin.PreviewSuffix}.{Settings.AppsDomain}";

    // A browser on an app origin, its own cookie for that origin sent when it holds a session there,
    // through the proxy, which says the browser's scheme was https.
    // signInState: the cookie the origin set as it sent the browser to sign in, which it holds the
    // callback to.
    public async Task<HttpResponseMessage> GetAsync(
        string host, string path, string? session = null, bool navigate = false, string? signInState = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, PagesAddress + path);
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        var cookies = new[]
        {
            session is null ? null : $"{AppSessions.CookieName}={session}",
            signInState is null ? null : $"{AppViewers.StateCookieName}={signInState}"
        }.OfType<string>().ToList();
        if (cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        if (navigate)
        {
            request.Headers.Add("Sec-Fetch-Mode", "navigate");
            request.Headers.Add("Accept", "text/html");
        }

        var response = await _browser.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    // A built app's page reading the household through the client library: a POST to the origin's
    // /_vfs/<operation> with the tool's own arguments, the app session's cookie and the page's Origin sent
    // as the browser sends them.
    // origin: another page's, as a sibling app's would send it.
    public async Task<HttpResponseMessage> ReadAsync(
        string host, string operation, JsonObject arguments, string? session, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{PagesAddress}{AppCalls.OriginPath}/{operation}")
        {
            Content = new StringContent(arguments.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Origin", origin ?? $"https://{host}");
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{AppSessions.CookieName}={session}");
        }

        var response = await _browser.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    // The client library reporting a runtime error from a page of that origin: its JSON POSTed to the
    // origin's /_errors with the app session's cookie, the page's own Origin and its user agent, as the
    // browser sends them. origin: another page's, as a sibling app's would send it.
    public async Task<HttpResponseMessage> ReportAsync(
        string host, string body, string? session, string? origin = null, string userAgent = "Mozilla/5.0 (Linux; Android 15) Test")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, PagesAddress + AppErrors.OriginPath)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Origin", origin ?? $"https://{host}");
        request.Headers.UserAgent.ParseAdd(userAgent);
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{AppSessions.CookieName}={session}");
        }

        var response = await _browser.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    // A built app's page turning its viewer's notifications on or off, or sending them one, through the client
    // library: a POST to the origin's /_notifications/<operation>. origin: another page's, as a sibling
    // app's would send it.
    public Task<HttpResponseMessage> NotifyAsync(
        string host, string operation, JsonObject body, string? session, string? origin = null) =>
        PostAsync(host, $"{AppNotifications.OriginPath}/{operation}", body.ToJsonString(), session, origin);

    public async Task<HttpResponseMessage> PostAsync(
        string host, string path, string body, string? session, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, PagesAddress + path)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Origin", origin ?? $"https://{host}");
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{AppSessions.CookieName}={session}");
        }

        var response = await _browser.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    // A built app's page asking its assistant through the client library: its JSON POSTed to the origin's
    // /_ask with the app session's cookie and the page's own Origin, as the browser sends them. The page
    // gives up when ct is cancelled. origin: another page's, as a sibling app's would send it.
    public Task<HttpResponseMessage> AskAsync(
        string host, string body, string? session, string? origin = null, CancellationToken ct = default) =>
        AskAsync(host, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), session, origin, ct);

    // An ask with images, as the client library sends one: a form of the ask's JSON and a part per image,
    // each with the name and type the page gave it.
    public Task<HttpResponseMessage> AskWithImagesAsync(
        string host, string ask, IEnumerable<(string Name, string Type, byte[] Bytes)> images, string? session,
        CancellationToken ct = default)
    {
        var form = new MultipartFormDataContent { { new StringContent(ask), AppAsks.AskField } };
        foreach (var (name, type, bytes) in images)
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            form.Add(part, AppAsks.FilesField, name);
        }

        return AskAsync(host, form, session, ct: ct);
    }

    public async Task<HttpResponseMessage> AskAsync(
        string host, HttpContent content, string? session, string? origin = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, PagesAddress + AppAsks.OriginPath) { Content = content };
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Origin", origin ?? $"https://{host}");
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{AppSessions.CookieName}={session}");
        }

        var response = await _browser.SendAsync(request, ct);
        await response.Content.LoadIntoBufferAsync(ct);
        return response;
    }

    // A conversation no ask ever has, for the probe AgentAsync sends.
    private const string ProbeConversation = "probe";

    // The agent as it dials this server's channel (`apps`), polling: what an ask sends arrives on its
    // Messages, and what it replies goes back on the wire.
    public async Task<McpChannelConnection> AgentAsync()
    {
        var agent = new McpChannelConnection(AppChannels.Apps, mcpSecret: McpTestSecret.Value, callTokens: McpTestSecret.CallTokens);
        _agents.Add(agent);
        await agent.ConnectAsync(Endpoint, CancellationToken.None);

        var emitter = _app.Services.GetRequiredService<Mcp.Hosting.ChannelNotificationEmitter>();
        await Eventually.Until(
            async ValueTask<bool> () => await emitter.EmitCancelAsync(
                new ChannelCancelNotification { ConversationId = ProbeConversation }),
            "the agent to be polling");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await agent.Messages.FirstAsync(cts.Token)).ConversationId.ShouldBe(ProbeConversation);
        return agent;
    }

    // The browser's round trip through a real accounts service up to its arrival back on the app's origin:
    // the app's redirect, the accounts service's answer to this person's session cookie. The callback's path
    // and query, and the state cookie the origin set on the way out.
    public async Task<(string Callback, string State)> SignInCallbackAsync(
        AccountsServer accounts, string host, string path, string session)
    {
        var toSignIn = await GetAsync(host, path, navigate: true);
        toSignIn.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var state = toSignIn.Headers.GetValues("Set-Cookie").ShouldHaveSingleItem().Split(';')[0]
            [(AppViewers.StateCookieName.Length + 1)..];
        using var request = new HttpRequestMessage(HttpMethod.Get, toSignIn.Headers.Location);
        request.Headers.Add("Cookie", $"{SessionCookie.Name}={session}");
        request.Headers.Accept.ParseAdd("text/html");
        var back = await accounts.Client().SendAsync(request);
        back.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var callback = back.Headers.Location.ShouldNotBeNull();
        // The proxy's scheme, which the apps server names its origin by.
        callback.Scheme.ShouldBe("https");
        callback.Host.ShouldBe(host);
        return (callback.PathAndQuery, state);
    }

    // The whole app sign-in of a person signed in to that accounts service: the app session's token, the
    // cookie that set it and where the callback sent the browser on.
    public async Task<(string Token, string SetCookie, string Location)> SignInThroughAsync(
        AccountsServer accounts, string host, string path, string session)
    {
        var (callback, state) = await SignInCallbackAsync(accounts, host, path, session);
        var arrived = await GetAsync(host, callback, navigate: true, signInState: state);
        arrived.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        var setCookies = arrived.Headers.GetValues("Set-Cookie").ToList();
        // The state is spent with the sign-in.
        setCookies.ShouldContain(c => c.StartsWith($"{AppViewers.StateCookieName}=;", StringComparison.Ordinal));
        var setCookie = setCookies.Single(c => c.StartsWith($"{AppSessions.CookieName}=", StringComparison.Ordinal));
        var token = setCookie.Split(';')[0][(AppSessions.CookieName.Length + 1)..];
        return (token, setCookie, arrived.Headers.Location.ShouldNotBeNull().OriginalString);
    }

    // An app session for this person on that origin, as the app sign-in would open one, its assertion
    // fresh.
    public string SessionFor(Account person, string host, string accountsSession = "accounts-session-1") =>
        Sessions.Open(person, accountsSession, AppOrigin.Parse(host, Settings.AppsDomain)!,
            TestAssertions.Of(person, AppChannels.Apps, now: Clock.GetUtcNow(), sessionId: accountsSession),
            Clock.GetUtcNow().AddHours(1));

    // A check's session for this person on that origin, as `./check` opens one, on its call token, reading the
    // household's configuration on that token (the stand-in reader believes any proof), until it ends.
    public string CheckSessionFor(Account person, string host, string callToken, DateTimeOffset expiresAt) =>
        Sessions.OpenCheck(person, AppOrigin.Parse(host, Settings.AppsDomain)!, callToken,
            Mcp.Hosting.CallHousehold.OfPerson(person.TenantId, callToken, _app.Services.GetRequiredService<IHouseholdConfiguration>()),
            expiresAt, new McpServerApps.Checks.CheckWrites());

    // A chat-client turn of this person's on one of the household's agents, its principal as the hub
    // stamps it; the test transport signs the call for that person.
    public static ConversationContext TurnOf(Account person, string agentId = "jonas") => new(
        agentId, "conversation-1", person.UserId, new ReplyTarget("signalr", "conversation-1"),
        Principal: new Principal("signalr", person.UserId, person));

    // A tool called as the agent calls it on a turn; null calls it for nobody.
    public async Task<JsonNode> CallAsync(string tool, Dictionary<string, object?> arguments, ConversationContext? turn)
    {
        var result = await _client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
            Meta = turn is null
                ? null
                : new JsonObject
                {
                    [ChannelProtocol.ConversationContextMetaKey] =
                        JsonSerializer.SerializeToNode(turn, ChannelProtocol.SerializerOptions)
                }
        });
        return JsonNode.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))!;
    }

    // The catalogue as the agent registers it on connecting, through its own connection: the home's
    // agents, each offering the deployment's patchable models, and each household's own box's models.
    public async Task RegisterAgentsAsync(
        IReadOnlyList<string> patchable, IReadOnlyDictionary<string, IReadOnlyList<PatchableModel>>? lemonade = null)
    {
        await using var agent = new McpChannelConnection(
            AppChannels.Apps, mcpSecret: McpTestSecret.Value, callTokens: McpTestSecret.CallTokens)
        {
            HouseholdLemonadeModels = lemonade is null ? null : () => lemonade
        };
        await agent.ConnectAsync(Endpoint, CancellationToken.None);
        var models = patchable.Select(id => new PatchableModel(id, id)).ToList();
        await agent.RegisterAgentsAsync(
            [new AgentCatalogEntry("jonas", "Jonas", null, "home/own-model", PatchableModels: models)], CancellationToken.None);
    }

    public Task<JsonNode> CreateAsync(Account person, string path, string content, bool overwrite = false) =>
        CallAsync("fs_create", new Dictionary<string, object?>
        {
            ["path"] = path, ["content"] = content, ["overwrite"] = overwrite, ["createDirectories"] = true
        }, TurnOf(person));

    public async Task<IReadOnlyList<string>> GlobAsync(Account person, string pattern, string basePath = "")
    {
        var glob = await CallAsync("fs_glob", new Dictionary<string, object?> { ["pattern"] = pattern, ["basePath"] = basePath },
            TurnOf(person));
        return glob["entries"]?.AsArray().Select(e => e!.GetValue<string>()).ToList()
               ?? throw new InvalidOperationException(glob.ToJsonString());
    }

    public Task<JsonNode> ExecAsync(Account person, string path, string command) =>
        CallAsync("fs_exec", new Dictionary<string, object?> { ["path"] = path, ["command"] = command }, TurnOf(person));

    public async Task<string> ReadAsync(Account person, string path)
    {
        var read = await CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = path }, TurnOf(person));
        return read["content"]?.GetValue<string>() ?? throw new InvalidOperationException(read.ToJsonString());
    }

    // A file of the mount whole, as a copy streams it: the byte read, a chunk at a time, unnumbered.
    public async Task<string> ReadWholeAsync(Account person, string path)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var chunk = await CallAsync("fs_blob_read",
                new Dictionary<string, object?> { ["path"] = path, ["offset"] = bytes.Count, ["length"] = 256 * 1024 }, TurnOf(person));
            bytes.AddRange(Convert.FromBase64String(chunk["contentBase64"]!.GetValue<string>()));
            if (chunk["eof"]!.GetValue<bool>())
            {
                return System.Text.Encoding.UTF8.GetString([.. bytes]);
            }
        }
    }

    // An app as the agent creates one: its manifest, then nothing else.
    public async Task<string> AppAsync(Account person, string slug, string name = "Glucose today")
    {
        var created = await CreateAsync(person, $"/{slug}/app.json", Manifest(name));
        return created["note"]?.GetValue<string>() ?? throw new InvalidOperationException(created.ToJsonString());
    }

    public static string Manifest(string name = "Glucose today") =>
        $$"""{"name":"{{name}}","accentColor":"#e9601f","description":"My glucose today.","reads":["/sugary"]}""";

    // What the server keeps on its volume, for the claims a caller cannot see through the mount (a
    // repository and its metadata gone).
    public IReadOnlyList<string> StoredDirectories(Account household) =>
        Directory.Exists(Path.Combine(Settings.StoragePath, household.TenantId))
            ? Directory.GetDirectories(Path.Combine(Settings.StoragePath, household.TenantId))
            : [];

    public async ValueTask DisposeAsync()
    {
        foreach (var agent in _agents)
        {
            await agent.DisposeAsync();
        }

        _browser.Dispose();
        await _client.DisposeAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
        TestPort.Release(Settings.Listeners.Mcp);
        TestPort.Release(Settings.Listeners.Pages);
        TestPort.Release(Settings.Listeners.Egress);
        Directory.Delete(Settings.StoragePath, recursive: true);
    }
}

// Each household's spaces section, the one default space until a test says otherwise; Down makes every
// read fail as an accounts service that cannot be asked does, Refuses as one that will not answer this
// server does.
public sealed class StandInSpaces
{
    private readonly ConcurrentDictionary<string, SpacesSection> _saved = new(StringComparer.Ordinal);

    public volatile bool Down;

    public volatile bool Refuses;

    // Every read runs out of time, as the reader's HttpClient times out: a cancellation nobody asked for.
    public volatile bool TimesOut;

    // The household shares this app as an app space (beside its default space), named so, an owner having
    // approved that reach (none: nothing).
    public void Share(string householdId, string appId, string name = "Glucose", AppReach? approved = null) =>
        _saved[householdId] = new SpacesSection
        {
            Spaces =
            [
                HouseholdSpace.Default,
                new HouseholdSpace { Slug = "shared", Name = name, AppId = appId, Order = 1, Approved = approved }
            ]
        };

    public void Unshare(string householdId) => _saved.TryRemove(householdId, out _);

    public SpacesSection Read(string householdId) =>
        Down ? throw new HttpRequestException("the accounts service is down")
        : Refuses ? throw new HouseholdConfigRefusedException(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven, "a stand-in refusal"))
        : TimesOut ? throw new TaskCanceledException("the accounts service took too long", new TimeoutException())
        : _saved.GetValueOrDefault(householdId) ?? new SpacesSection();
}

// Who every household's agents are (AppsServer.HouseholdAgents); Down makes the read fail as an outage does.
public sealed class StandInAgentNames
{
    public volatile bool Down;

    public volatile HouseholdPaying? Paying;
}

// Whether every household's apps feature is on; Down, Refuses and TimesOut as StandInSpaces' are.
public sealed class StandInAppsFeature
{
    public volatile bool On = true;

    public volatile bool Down;

    public volatile bool Refuses;

    public volatile bool TimesOut;

    public AppsFeature Read(string householdId) =>
        Down ? throw new HttpRequestException("the accounts service is down")
        : Refuses ? throw new HouseholdConfigRefusedException(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven, "a stand-in refusal"))
        : TimesOut ? throw new TaskCanceledException("the accounts service took too long", new TimeoutException())
        : new AppsFeature(On);
}

// Each household's section of one kind (its app asks, its app storage), none set until a test sets one; Down
// makes every read fail as an accounts service that cannot be asked does, Refuses as one that will not answer
// this server does, TimesOut as the reader giving up on one too slow.
public sealed class StandInSection<T> where T : class, new()
{
    private readonly ConcurrentDictionary<string, T> _saved = new(StringComparer.Ordinal);

    public volatile bool Down;

    public volatile bool Refuses;

    // Every read runs out of time, as the reader's HttpClient times out: a cancellation nobody asked for.
    public volatile bool TimesOut;

    public void Set(string householdId, T section) => _saved[householdId] = section;

    // How often it was asked, answered or not.
    public int Reads => _reads;

    private int _reads;

    public T Read(string householdId)
    {
        Interlocked.Increment(ref _reads);
        return Down ? throw new HttpRequestException("the accounts service is down")
            : Refuses ? throw new HouseholdConfigRefusedException(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven, "a stand-in refusal"))
            : TimesOut ? throw new TaskCanceledException("the accounts service took too long", new TimeoutException())
            : _saved.GetValueOrDefault(householdId) ?? new T();
    }
}