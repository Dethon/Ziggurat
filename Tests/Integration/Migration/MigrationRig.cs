using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.Security;
using Domain.Security.Sealing;
using Domain.Security.Signing;
using HouseholdMigration;
using Infrastructure.Clients.Accounts;
using McpServerSugary.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;
using SugarySettings = McpServerSugary.Settings.SugarySettings;

namespace Tests.Integration.Migration;

// Everything the migration reaches in the stack, stood up for one test: the accounts service in this
// process, admitting the migration's credential; the class's Redis; a Sugary log and a voices folder
// in a directory of the test's own. The run is the container's command, handed the settings its
// compose service would be.
public sealed class MigrationRig : IAsyncDisposable
{
    public const string Credential = "migration-credential";
    private const string TelegramCredential = "telegram-credential";
    private const string IdealistaCredential = "idealista-credential";
    private const string SignalRCredential = "signalr-credential";
    private const string AgentCredential = "agent-credential";

    // The browse server's key: what the old records were sealed with and the new ones will be.
    public static readonly SealingKey StateKey = SealingKey.Generate();

    private readonly ServiceProvider _sugary;

    private MigrationRig(AccountsServer accounts, string redis, int memoryDimension, string directory, ServiceProvider sugary)
    {
        Accounts = accounts;
        Directory = directory;
        _sugary = sugary;
        Settings = new MigrationSettings
        {
            RedisConnectionString = redis,
            Accounts = new AccountsEndpoint { BaseUrl = accounts.Address.ToString(), Credential = Credential },
            Logins = new LoginsSettings { StateKey = Convert.ToBase64String(StateKey.Export()) },
            SugaryDatabasePath = Path.Combine(directory, "sugary", "sugary.db"),
            VoicesPath = Path.Combine(directory, "voices"),
            MemoryDimension = memoryDimension
        };
    }

    public AccountsServer Accounts { get; }

    public string Directory { get; }

    public MigrationSettings Settings { get; }

    public string Voices => Settings.VoicesPath;

    public IDbContextFactory<SugaryDbContext> Sugary => _sugary.GetRequiredService<IDbContextFactory<SugaryDbContext>>();

    public SugaryDbContext SugaryOf(Account person) => _sugary.GetRequiredService<SugaryStore>().For(person);

    public static async Task<MigrationRig> StartAsync(RedisFixture redis, int memoryDimension)
    {
        var accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string>
            {
                ["household-migration"] = Credential, ["mcp-channel-telegram"] = TelegramCredential,
                ["mcp-idealista"] = IdealistaCredential, ["mcp-channel-signalr"] = SignalRCredential, ["agent"] = AgentCredential
            }
        });
        var directory = Path.Combine(Path.GetTempPath(), "household-migration-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Path.Combine(directory, "voices"));
        // The store as the Sugary server's own start leaves it, copied from the run's one migrated file:
        // migrating a fresh one for each rig was a good part of what a rig cost.
        var settings = new SugarySettings { DatabasePath = Path.Combine(directory, "sugary", "sugary.db") };
        await SugaryServer.FromTemplateAsync(settings);
        var sugary = new ServiceCollection().AddSugaryStore(settings).BuildServiceProvider();
        return new MigrationRig(accounts, redis.ConnectionString, memoryDimension, directory, sugary);
    }

    // The run as the operator types it: the people's file, then the arguments.
    public Task<(int Exit, string Output)> RunAsync(object people, params string[] args) => RunAsync(people, null, args);

    // The same, with what the operator pipes into it on its input.
    public async Task<(int Exit, string Output)> RunAsync(object people, string? input, params string[] args)
    {
        var file = Path.Combine(Directory, $"people-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { people }));
        await using var output = new StringWriter();
        using var piped = new StringReader(input ?? "");
        var exit = await HouseholdMigrationCommand.RunAsync(
            ["--people", file, .. args], Settings, output, CancellationToken.None, piped);
        return (exit, output.ToString());
    }

    // Whose account a Telegram id is, asked the way the bot asks.
    public async Task<Account> AccountOfAsync(long telegramId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/accounts/internal/resolve")
        {
            Content = JsonContent.Create(new { channel = "telegram", identity = $"{telegramId}" })
        };
        request.Headers.Add("Authorization", $"Bearer {TelegramCredential}");
        var response = await Accounts.Client().SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"nobody holds Telegram {telegramId}");
        var resolved = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        return new Account(resolved["tenantId"]!.GetValue<string>(), resolved["userId"]!.GetValue<string>());
    }

    // The household the accounts service made as it first started, which the run imports into.
    public async Task<string> HomeHouseholdAsync()
    {
        await using var db = await Accounts
            .Service<IDbContextFactory<global::Accounts.Store.AccountsDbContext>>().CreateDbContextAsync();
        return await db.Tenants.Where(t => t.IsHome).Select(t => t.Id).SingleAsync();
    }

    // What the account's own session is told about them.
    public async Task<JsonObject> MeAsync(Account account)
    {
        var page = Accounts.SignedIn(await Accounts.MintSessionAsync(account.UserId));
        return JsonNode.Parse(await (await page.GetAsync("/accounts/me")).Content.ReadAsStringAsync())!.AsObject();
    }

    // The household's configuration as each of its readers asks for it: the agent with its own token,
    // the Telegram server for every household's bots, Idealista on a call made for a person, and the
    // chat client's hub on a signed-in person's assertion.
    public HouseholdConfigurationClient Reader(ConfigurationReader reader) => reader switch
    {
        ConfigurationReader.Agent => new HouseholdConfigurationClient(Accounts.Client(), AgentCredential,
            HouseholdConfigurationClient.AgentToken(McpTestSecret.CallTokens), null, TimeProvider.System, TimeSpan.Zero),
        ConfigurationReader.Telegram => Client(TelegramCredential),
        ConfigurationReader.Idealista => Client(IdealistaCredential),
        _ => Client(SignalRCredential)
    };

    // What Idealista is handed with a call the agent made for the person.
    public static HouseholdProof IdealistaCall(Account person) =>
        HouseholdProof.OfCallToken(McpTestSecret.CallTokens.For(
            IdentityClaims.Person(person.UserId, person.TenantId, "signalr", ["owner"]),
            TokenAudiences.CallTo(ServerAddress.Named("mcp-idealista"))));

    // What the hub proves the household with: the person's signed-in assertion for the chat client.
    public async Task<HouseholdProof> SignedInAsync(Account person)
    {
        await using var db = await Accounts
            .Service<IDbContextFactory<global::Accounts.Store.AccountsDbContext>>().CreateDbContextAsync();
        var user = await db.Users.SingleAsync(u => u.Id == person.UserId);
        return HouseholdProof.OfAssertion(Accounts.Service<global::Accounts.Signing.Assertions>().Of(user, "signalr"));
    }

    private HouseholdConfigurationClient Client(string credential) =>
        new(Accounts.Client(), credential, null, null, TimeProvider.System, TimeSpan.Zero);

    public async ValueTask DisposeAsync()
    {
        await Accounts.DisposeAsync();
        await _sugary.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        System.IO.Directory.Delete(Directory, recursive: true);
    }
}

public enum ConfigurationReader
{
    Agent,
    Telegram,
    Idealista,
    ChatClient
}