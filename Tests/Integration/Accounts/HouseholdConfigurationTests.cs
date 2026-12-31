using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Accounts.Commands;
using Accounts.Store;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

// A household's configuration as the accounts service keeps and answers it: sections stored
// and carried forward to their current shape, secrets sealed at rest and unsealed only into the view
// of the server they belong to, the household taken from what the asker was handed for it and never
// from what it names, a save announced to every reader, and the master key rotated without
// re-sealing a secret.
//   HouseholdConfigurationTests.cs                the server, the credentials and the asking helpers
//   HouseholdConfigurationTests.Sections.cs       schema versions, defaults, sealing, the Lemonade box's rules
//   HouseholdConfigurationTests.SharedServers.cs  what each shared server reads, and on which proof
//   HouseholdConfigurationTests.Proofs.cs         what proves a household, and what is refused
//   HouseholdConfigurationTests.AgentView.cs      the agent's view: any household, the home, every household
//   HouseholdConfigurationTests.Commands.cs       saves announced, get and set, master key rotation
public partial class HouseholdConfigurationTests(RedisFixture redis) : IClassFixture<RedisFixture>
{
    private const string Agent = "agent-credential";
    private const string Idealista = "idealista-credential";
    private const string Scheduling = "scheduling-credential";
    private const string SignalR = "signalr-credential";
    private const string Telegram = "telegram-credential";
    private const string Sugary = "sugary-credential";
    private const string Timers = "timers-credential";
    private const string Apps = "apps-credential";
    private const string Mail = "mail-credential";

    private const string OpenRouterKey = "sk-or-v1-household-openrouter-key";
    private const string IdealistaKey = "idealista-api-key-of-the-household";
    private const string IdealistaSecret = "idealista-secret-of-the-household";
    private const string JackToken = "111111:jack-bot-token-of-the-household";

    private static readonly string _keys = $$"""
        {
          "schemaVersion": 1,
          "openRouter": { "apiKey": "{{OpenRouterKey}}" },
          "idealista": { "apiKey": "{{IdealistaKey}}", "secret": "{{IdealistaSecret}}" },
          "telegramBots": { "jack": { "token": "{{JackToken}}" } }
        }
        """;

    private const string BraveKey = "BSA-brave-key-of-the-household";

    private Task<AccountsServer> StartAsync(string? masterKey = null, string? directory = null, string? agentKeysUrl = null) =>
        AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string>
            {
                ["agent"] = Agent,
                ["mcp-idealista"] = Idealista,
                ["mcp-scheduling"] = Scheduling,
                ["mcp-channel-signalr"] = SignalR,
                ["mcp-channel-telegram"] = Telegram,
                ["mcp-sugary"] = Sugary,
                ["mcp-timers"] = Timers,
                ["mcp-apps"] = Apps,
                ["mcp-mail"] = Mail
            },
            Redis = new() { ConnectionString = redis.ConnectionString },
            AgentKeysUrl = agentKeysUrl ?? s.AgentKeysUrl,
            HouseholdConfig = new() { MasterKey = masterKey ?? AccountsServer.MasterKey }
        }, directory);

    private static string AgentToken() =>
        McpTestSecret.CallTokens.For(
            IdentityClaims.Nobody(HouseholdConfigProtocol.AgentTokenChannel), TokenAudiences.HouseholdConfiguration);

    // The agent's call token for one server, acting for a person of the household.
    private static string CallToken(string server, string household, string person) =>
        McpTestSecret.CallTokens.For(IdentityClaims.Person(person, household, "signalr", ["owner"]),
            TokenAudiences.CallTo(ServerAddress.Named(server)));

    // The call token for a household's own web search, signed for its tunnelled address.
    private static string WebSearchToken(string serverHousehold, string household, string person) =>
        McpTestSecret.CallTokens.For(IdentityClaims.Person(person, household, "signalr", ["owner"]),
            TokenAudiences.CallTo(ServerAddress.Tunnelled(serverHousehold, HouseholdServerNames.WebSearch)));

    private static async Task<AgentHouseholdConfig> AgentViewAsync(AccountsServer server, string household) =>
        await AskAsync<AgentHouseholdConfig>(server, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household, AgentToken()));

    private static async Task<T> AskAsync<T>(AccountsServer server, string credential, string view, object query)
    {
        var response = await PostAsync(server, credential, view, query);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web))!;
    }

    private static async Task<string> RawAsync(AccountsServer server, string credential, string view, object query)
    {
        var response = await PostAsync(server, credential, view, query);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return body;
    }

    private static Task<HttpResponseMessage> PostAsync(AccountsServer server, string credential, string view, object query)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, HouseholdConfigProtocol.PathOf(view))
        {
            Content = JsonContent.Create(query)
        };
        request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
        return server.Client().SendAsync(request);
    }

    private static async Task<HouseholdConfigRefused> RefusalAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, body);
        return JsonSerializer.Deserialize<HouseholdConfigRefused>(body, JsonSerializerOptions.Web)!;
    }

    private static Task<(int Exit, string Output)> SetAsync(AccountsServer server, string household, string section, string document) =>
        server.RunAsync(server.Settings, document,
            AccountsCommand.SetHouseholdConfig, "--household", household, "--section", section, "--file", "-");

    private static async Task<string> StoredAsync(AccountsServer server, string household, string section)
    {
        await using var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        return (await db.HouseholdSections.SingleAsync(s => s.TenantId == household && s.Section == section)).Document;
    }

    private async Task<ConcurrentBag<HouseholdConfigSaved>> ListenAsync(string household)
    {
        var heard = new ConcurrentBag<HouseholdConfigSaved>();
        await redis.Connection.GetSubscriber().SubscribeAsync(
            RedisChannel.Literal(HouseholdConfigProtocol.SavedChannel),
            (_, message) =>
            {
                var saved = JsonSerializer.Deserialize<HouseholdConfigSaved>(message.ToString(), JsonSerializerOptions.Web)!;
                if (saved.HouseholdId == household)
                {
                    heard.Add(saved);
                }
            });
        return heard;
    }
}