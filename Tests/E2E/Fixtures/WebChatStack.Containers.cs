using System.Diagnostics;
using System.Net;
using System.Text;
using Domain.DTOs.Channel;
using Domain.Security;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Tests.Integration.Fixtures;

namespace Tests.E2E.Fixtures;

internal sealed partial class WebChatStack
{
    private async Task StartContainersAsync(CancellationToken ct)
    {
        var stackElapsed = Stopwatch.StartNew();
        _network = TestContainers.Network()
            .WithName($"e2e-webchat-{Guid.NewGuid():N}")
            .Build();
        await _network.CreateAsync(ct);

        var mcpVaultImageName = E2EImages.McpVault.ImageName;
        var signalRImageName = E2EImages.ChannelSignalR.ImageName;
        var agentImageName = E2EImages.Agent.ImageName;
        var webuiImageName = E2EImages.WebUi.ImageName;

        // The stack image, not plain redis: without RediSearch topic search degrades to empty results,
        // and E2E would pass on the fallback instead of the feature.
        _redis = TestContainers.Container("redis/redis-stack-server:latest")
            .WithName($"redis-{Guid.NewGuid():N}")
            .WithNetwork(_network)
            .WithNetworkAliases("redis")
            .WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6379))
            .Build();

        _mcpVault = TestContainers.Container(mcpVaultImageName)
            .WithNetwork(_network)
            .WithNetworkAliases("mcp-vault")
            .WithEnvironment("VAULTPATH", "/vault")
            // A tmpfs, world-writable as Docker makes one, so a test can write the note an app reads.
            .WithTmpfsMount("/vault")
            .WithEnvironment("MCP__SHAREDSECRET", McpTestSecret.For("mcp-vault"))
            .WithEnvironment("MCP__AUDIENCE", "mcp-vault")
            .WithEnvironment("MCP__AGENTKEYSURL", AgentKeysUrl)
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(8080))
            .Build();

        // The home's zone, as a meal is filed under the month it was eaten in Madrid. A tmpfs stands in
        // for compose's volume, so the log and the uploads keep their shipped paths and start empty.
        _mcpSugary = TestContainers.Container(E2EImages.McpSugary.ImageName)
            .WithNetwork(_network)
            .WithNetworkAliases("mcp-sugary")
            .WithTmpfsMount("/data")
            .WithEnvironment("TZ", "Europe/Madrid")
            .WithEnvironment("MCP__SHAREDSECRET", McpTestSecret.For("mcp-sugary"))
            .WithEnvironment("MCP__AUDIENCE", "mcp-sugary")
            .WithEnvironment("MCP__AGENTKEYSURL", AgentKeysUrl)
            .WithEnvironment("TURNTIMEOUTSECONDS", ((int)SugaryTurnTimeout.TotalSeconds).ToString())
            .WithPortBinding(8080, true)
            // 401 to a request naming nobody, once the database is migrated and the routes are bound.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/api/session")
                    .ForStatusCode(HttpStatusCode.Unauthorized)))
            .Build();

        // Started before the accounts store is seeded, which none of them reads.
        var redisStarted = E2ETrace.TimeAsync("start:redis", () => _redis.StartPatientlyAsync(ct));
        var vaultStarted = E2ETrace.TimeAsync("start:vault", () => _mcpVault.StartPatientlyAsync(ct));
        var sugaryStarted = E2ETrace.TimeAsync("start:sugary", () => _mcpSugary.StartPatientlyAsync(ct));

        _webui = TestContainers.Container(webuiImageName)
            .WithNetwork(_network)
            .WithNetworkAliases("webui")
            .WithPortBinding(8080, true)
            // Empty string: browser falls back to relative /hubs/chat, which Caddy routes to mcp-channel-signalr
            .WithEnvironment("AGENTURL", "")
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/manifest.webmanifest")))
            .Build();

        var webUiStarted = E2ETrace.TimeAsync("start:webui", () => _webui.StartPatientlyAsync(ct));

        var whisperPortTask = StartWhisperStubAsync();
        var whisperPort = await whisperPortTask;

        _mcpChannelSignalR = TestContainers.Container(signalRImageName)
            .WithNetwork(_network)
            .WithNetworkAliases("mcp-channel-signalr")
            .WithPortBinding(8080, true)
            .WithEnvironment("REDISCONNECTIONSTRING", "redis:6379")
            // StopReturnsQueue's dump reads these.
            .WithEnvironment("Logging__LogLevel__McpChannelSignalR.Hubs.ChatHub", "Debug")
            .WithEnvironment("MCP__SHAREDSECRET", McpTestSecret.For("mcp-channel-signalr"))
            .WithEnvironment("MCP__AUDIENCE", "mcp-channel-signalr")
            .WithEnvironment("MCP__AGENTKEYSURL", AgentKeysUrl)
            .WithExtraHost("host.docker.internal", "host-gateway")
            // Every household's voice server is the one stub, dialled directly: the relay's part is
            // HouseholdSpeechRelayTests', and nothing here is about which household a page is in.
            .WithEnvironment("VOICEHUB__BASEURL", $"http://host.docker.internal:{whisperPort}/")
            .WithEnvironment("DICTATION__MAXLENGTH", RecordingCap.ToString())
            // A follow-up window nobody speaks into is waited out whole by the voice-mode case.
            .WithEnvironment("VOICEMODE__ENDPOINTING__WINDOWMS", "3000")
            // One row a page, so a suite that can afford two conversations still exercises the second fetch.
            .WithEnvironment("RETENTION__PAGESIZE", "1")
            .WithEnvironment("AGENTS__0__ID", "test-agent")
            .WithEnvironment("AGENTS__0__NAME", "Test Agent")
            .WithEnvironment("AGENTS__1__ID", "vision-agent")
            .WithEnvironment("AGENTS__1__NAME", "Vision Agent")
            .WithEnvironment("APPSURL", "http://mcp-apps:8080")
            // A TCP check returns before Kestrel has bound its routes.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r
                    .ForPort(8080)
                    .ForPath("/hubs/chat/negotiate")
                    .WithMethod(HttpMethod.Post)))
            .Build();
        // The hub exits if it cannot reach redis as it starts.
        var signalRStarted = StartAfterAsync(redisStarted, "start:signalr", _mcpChannelSignalR, ct);

        // A port taken here rather than one Docker picks: the accounts service must be told its origin
        // before Caddy exists (a passkey's relying party cannot be an IP, and sign-in returns only to
        // the origins it was given), and the host-only session cookie needs pages and sign-in on one host.
        _caddyPort = TestPort.GetAvailable();
        AppsPort = TestPort.GetAvailable();
        var baseUrl = $"http://localhost:{_caddyPort}";

        // So an owner's key is never put to a real provider.
        _keyProviders = await FakeKeyProviders.StartAsync(forContainers: true);

        // The agent reaches it, and Jev under the same root, through the host's gateway.
        _model = await FakeOpenRouter.StartAsync(forContainers: true);

        var seededStore = await E2ETrace.TimeAsync("seed:accounts", () => SeedAccountsStoreAsync(ct));
        _accounts = TestContainers.Container(E2EImages.Accounts.ImageName)
            // Not under /data, a tmpfs mounted at start over anything copied there at create; nor copied
            // by a shell entrypoint, which drops the CALLERS__<host> variables a hyphen makes no shell name of.
            .WithResourceMapping(seededStore, FilePath.Of(SeededStorePath), AppUid, AppUid,
                UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.GroupRead | UnixFileModes.OtherRead)
            .WithEnvironment("DATABASEPATH", SeededStorePath)
            .WithEnvironment("HOUSEHOLDCONFIG__MASTERKEY", _masterKey)
            .WithNetwork(_network)
            .WithNetworkAliases("accounts")
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithEnvironment("KEYPROBES__OPENROUTERURL", _keyProviders.OpenRouterUrlOn("host.docker.internal"))
            .WithEnvironment("KEYPROBES__IDEALISTAURL", _keyProviders.RootOn("host.docker.internal"))
            .WithEnvironment("KEYPROBES__BRAVESEARCHURL", _keyProviders.BraveSearchUrlOn("host.docker.internal"))
            .WithEnvironment("KEYPROBES__TELEGRAMURL", _keyProviders.RootOn("host.docker.internal"))
            .WithTmpfsMount("/data")
            .WithEnvironment("WEBAUTHN__RELYINGPARTYID", "localhost")
            .WithEnvironment("ALLOWEDORIGINS__0", baseUrl)
            .WithEnvironment("PUBLICBASEURL", baseUrl)
            .WithEnvironment("SIGNING__PRIVATEKEY", TestSigningKeys.Accounts)
            .WithEnvironment("CALLERS__mcp-channel-signalr", McpTestSecret.For("mcp-channel-signalr"))
            // A save nobody could be told of is a failed command.
            .WithEnvironment("REDIS__CONNECTIONSTRING", "redis:6379")
            .WithEnvironment("CALLERS__mcp-sugary", McpTestSecret.For("mcp-sugary"))
            .WithEnvironment("AGENTKEYSURL", AgentKeysUrl)
            // The stack runs no Observability host, and its shipped name is one no resolver here knows: each
            // read of a household's usage waited eight seconds for that answer. A closed port refuses at once.
            .WithEnvironment("OBSERVABILITYURL", "http://127.0.0.1:1")
            .WithEnvironment("CALLERS__agent", AgentCredential)
            .WithEnvironment("CALLERS__mcp-apps", McpTestSecret.For("mcp-apps"))
            .WithEnvironment("APPSDOMAIN", AppsDomain)
            .WithEnvironment("APPSURL", "http://mcp-apps:8080")
            // A household's default zone is this service's TZ.
            .WithEnvironment("TZ", "Europe/Madrid")
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/accounts/sign-in")))
            .Build();

        // Each container starts as soon as what it needs at start is up, not when a whole stage is. The
        // agent reads the home's agents from accounts and registers them with the hub as it starts (a
        // failed first read leaves the hub's catalogue empty), so it follows those two and redis; Caddy's
        // readiness asks sign-in through accounts.
        var accountsStarted = E2ETrace.TimeAsync("start:accounts", () => _accounts.StartPatientlyAsync(ct));

        // No check browser: no check runs here.
        _mcpApps = TestContainers.Container(E2EImages.McpApps.ImageName)
            .WithNetwork(_network)
            .WithNetworkAliases("mcp-apps")
            .WithTmpfsMount("/data")
            .WithEnvironment("APPSDOMAIN", AppsDomain)
            .WithEnvironment("MCP__SHAREDSECRET", McpTestSecret.For("mcp-apps"))
            .WithEnvironment("MCP__AUDIENCE", "mcp-apps")
            .WithEnvironment("MCP__AGENTKEYSURL", AgentKeysUrl)
            .WithEnvironment("PUBLICBASEURL", baseUrl)
            .WithEnvironment("ACCOUNTS__JWKSURL", "http://accounts:8080/accounts/internal/jwks")
            .WithEnvironment("REDISCONNECTIONSTRING", "redis:6379")
            .WithEnvironment("AGENTURL", "http://agent:8080")
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath(global::Domain.Apps.PersonsApps.Path)
                    .ForStatusCode(HttpStatusCode.Unauthorized)))
            .Build();
        var appsStarted = StartAfterAsync(redisStarted, "start:apps", _mcpApps, ct);

        // E2E_AGENT_LOG_LEVEL=Debug when a failing run needs the agent's own account of a turn.
        var agentLogLevel = Environment.GetEnvironmentVariable("E2E_AGENT_LOG_LEVEL") ?? "Information";
        // Replaces the image's appsettings.json, whose channels and MCP endpoints do not exist here.
        var e2EAppSettings = Encoding.UTF8.GetBytes($$"""
            {
              "openRouter": { "apiUrl": "{{_model.ApiUrlOn("host.docker.internal")}}", "apiKey": "{{DeploymentModelKey}}" },
              "typeSafe": { "apiUrl": "{{_model.RootOn("host.docker.internal")}}" },
              "redis": { "connectionString": "redis:6379" },
              // Without these the model/effort menu never renders, so nothing in the suite ever
              // exercised the control the drawer's gesture bugs live next to.
              "patchableModels": [
                { "id": "~deepseek/deepseek-v4-flash-latest:nitro", "name": "DeepSeek V4 Flash" },
                // An effort of its own, as the deployment's Astra has, for the menu that offers it. And
                // summarised after a first round of tools, as a deployment's model is after hours of them
                // (TurnActivitySummarisedE2ETests): this one alone, or any turn that listed a full vault
                // would lose its round to a summary.
                {
                  "id": "google/gemini-3.1-flash-lite", "name": "Gemini 3.1 Flash Lite", "efforts": [ "persistent" ],
                  "compactAtTokens": 4000
                }
              ],
              // The one worker an agent with `subagents` can run: it thinks, and reaches the vault.
              "subAgents": [
                {
                  "id": "finder", "name": "Finder", "description": "Finds files in the vault",
                  "reasoningEffort": "low", "mcpServerEndpoints": ["http://mcp-vault:8080/mcp"]
                }
              ],
              // The app's messages name no agent; the deployment routes the channel to sugary.
              "agentDefaults": { "byChannel": { "sugary": "sugary" } },
              // The apps server it dials, and whose built apps' reads it answers on that server's credential.
              "sharedServers": { "apps": "http://mcp-apps:8080/mcp" },
              "channelEndpoints": [
                // WebChat hosts the review copy of every estimate, as it does in the deployment.
                // Under the id the deployment gives it: the hub's assertions name `signalr`, and the agent
                // refuses a turn whose assertion names another channel than the one it came on.
                // It draws each reply's tool calls, as in the deployment.
                { "channelId": "signalr", "endpoint": "http://mcp-channel-signalr:8080/mcp", "hostsReviewCopies": true, "showsToolCalls": true },
                { "channelId": "sugary", "endpoint": "http://mcp-sugary:8080/mcp" },
                // A built app's asks, on the apps server's own channel, as in the deployment.
                { "channelId": "apps", "endpoint": "http://mcp-apps:8080/mcp" }
              ],
              // A stopped turn's end, traced at Debug: StopReturnsQueue's turn once ended keeping nothing and
              // saying nothing, and the dump reads these.
              "Logging": { "LogLevel": {
                "Default": "{{agentLogLevel}}",
                "Domain.Monitor.ChatMonitor": "Debug",
                "Infrastructure.Agents.ChatClients.RedisChatMessageStore": "Debug"
              } }
            }
            """);

        _agent = TestContainers.Container(agentImageName)
            .WithNetwork(_network)
            .WithNetworkAliases("agent")
            .WithCommand("--chat", "Web", "--reasoning")
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithResourceMapping(e2EAppSettings, FilePath.Of("/app/appsettings.json"))
            .WithEnvironment("MCP__SECRETS__mcp-vault", McpTestSecret.For("mcp-vault"))
            .WithEnvironment("MCP__SECRETS__mcp-sugary", McpTestSecret.For("mcp-sugary"))
            .WithEnvironment("MCP__SECRETS__mcp-channel-signalr", McpTestSecret.For("mcp-channel-signalr"))
            .WithEnvironment("MCP__SECRETS__mcp-apps", McpTestSecret.For("mcp-apps"))
            .WithEnvironment("AGENTAPI__SHAREDSECRET", AgentCredential)
            // The tests' own clients sign with the same key, so they are the agent as far as servers can tell.
            .WithEnvironment("SIGNING__PRIVATEKEY", TestSigningKeys.Agent)
            // No published port to probe.
            .WithWaitStrategy(TestContainers.Logged("Application started"))
            .Build();

        await Task.WhenAll(redisStarted, accountsStarted, signalRStarted);
        var agentStarted = E2ETrace.TimeAsync("start:agent", () => _agent.StartPatientlyAsync(ct));

        // Mirrors DockerCompose/caddy/Caddyfile's main host, minus TLS.
        static string @checked(string matcher, string upstream, string channel = ChannelIds.SignalR) =>
            $"    handle {matcher}{{\n" +
            "        forward_auth accounts:8080 {\n" +
            $"            uri /accounts/verify?channel={channel}\n" +
            "            copy_headers X-Ziggurat-User X-Ziggurat-Tenant X-Ziggurat-Roles X-Ziggurat-Assertion\n" +
            "        }\n" +
            $"        reverse_proxy {upstream}\n" +
            "    }\n";

        // The apps domain on https with Caddy's local certificate, as an app's link is https and names no
        // port. No redirects: the main host stays plain http on :80.
        var testCaddyfile =
            "{\n" +
            "    skip_install_trust\n" +
            "    auto_https disable_redirects\n" +
            "}\n" +
            $"*.{AppsDomain} {{\n" +
            "    tls internal\n" +
            "    reverse_proxy mcp-apps:8081\n" +
            "}\n" +
            ":80 {\n" +
            @checked("/hubs/* ", "mcp-channel-signalr:8080") +
            @checked("/api/attachments* ", "mcp-channel-signalr:8080") +
            @checked("/api/dictation* ", "mcp-channel-signalr:8080") +
            @checked("/api/voice-mode/* ", "mcp-channel-signalr:8080") +
            "    handle /api/agents* {\n" +
            "        reverse_proxy agent:8080\n" +
            "    }\n" +
            "    handle /accounts/internal/* {\n" +
            "        respond 404\n" +
            "    }\n" +
            "    handle /accounts/verify* {\n" +
            "        respond 404\n" +
            "    }\n" +
            @checked("/accounts/admin/* ", "accounts:8080", AppChannels.Admin) +
            "    handle /accounts/* {\n" +
            "        reverse_proxy accounts:8080\n" +
            "    }\n" +
            "    @shell {\n" +
            "        not header Sec-Fetch-Mode navigate\n" +
            "        not header Accept *text/html*\n" +
            "        not path /api/*\n" +
            "    }\n" +
            "    handle @shell {\n" +
            "        reverse_proxy webui:8080\n" +
            "    }\n" +
            @checked("", "webui:8080") +
            "}\n";

        var caddyfileBytes = Encoding.UTF8.GetBytes(testCaddyfile);

        // Sign-in is the one page nothing checks, and proves the route to the accounts service.
        _caddy = TestContainers.Container("caddy:2-alpine")
            .WithNetwork(_network)
            .WithNetworkAliases("caddy")
            .WithPortBinding(_caddyPort, 80)
            .WithPortBinding(AppsPort, 443)
            .WithResourceMapping(caddyfileBytes, FilePath.Of("/etc/caddy/Caddyfile"))
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(80).ForPath("/accounts/sign-in")))
            .Build();
        await webUiStarted;
        try
        {
            await E2ETrace.TimeAsync("start:caddy", () => _caddy.StartPatientlyAsync(ct));
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            throw new TimeoutException($"Caddy never answered sign-in through port {_caddyPort}. {await CaddyDiagnosisAsync()}", e);
        }
        await ReadyAsync([("agent", agentStarted, _agent), ("vault", vaultStarted, _mcpVault),
            ("sugary", sugaryStarted, _mcpSugary), ("apps", appsStarted, _mcpApps)]);

        // The hub's negotiate answering a session proves Caddy -> session check -> hub end to end.
        var probe = _probe!;
        using var httpClient = new HttpClient();
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var deadline = DateTime.UtcNow.Add(TimeSpan.FromMinutes(2));
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var negotiate = new HttpRequestMessage(
                    HttpMethod.Post, $"{baseUrl}/hubs/chat/negotiate?negotiateVersion=1");
                negotiate.Headers.Add("Cookie", $"ziggurat_session={probe.Session}");
                var response = await httpClient.SendAsync(negotiate, ct);
                if (response.IsSuccessStatusCode)
                {
                    break;
                }
            }
            catch
            {
                // ignore connection errors during startup
            }
            await Task.Delay(250, ct);
        }

        E2ETrace.Write("start:total", stackElapsed.Elapsed.TotalSeconds);
        SugaryUrl = $"http://{_mcpSugary.Hostname}:{_mcpSugary.GetMappedPublicPort(8080)}";
        SugaryMcpEndpoint = $"{SugaryUrl}/mcp";
        AppsMcpEndpoint = $"http://{_mcpApps.Hostname}:{_mcpApps.GetMappedPublicPort(8080)}/mcp";
        VaultMcpEndpoint = $"http://{_mcpVault.Hostname}:{_mcpVault.GetMappedPublicPort(8080)}/mcp";
        WebChatUrl = $"{baseUrl}/";
    }

    private static async Task StartAfterAsync(Task before, string what, IContainer container, CancellationToken ct)
    {
        await before;
        await E2ETrace.TimeAsync(what, () => container.StartPatientlyAsync(ct));
    }
}