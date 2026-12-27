using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Accounts;
using Accounts.Commands;
using Accounts.Internal;
using Accounts.Sessions;
using Accounts.Settings;
using Accounts.Store;
using Domain.DTOs.Admin;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Security.Sealing;
using Domain.Security.Signing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Integration.Fixtures;

// The accounts service booted through its shipped composition on a real port, with a database of
// its own in a directory of its own, and its clock in the test's hands: a link's week is advanced
// rather than waited. It is addressed as localhost, which a browser treats as a secure context, so
// a passkey ceremony runs against it as it would against the deployment.
public sealed partial class AccountsServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly int _port;
    private readonly string _directory;
    private readonly bool _ownsDirectory;

    private AccountsServer(
        WebApplication app, AccountsSettings settings, FakeTimeProvider clock, int port, string directory, bool ownsDirectory)
    {
        _app = app;
        Settings = settings;
        Clock = clock;
        _port = port;
        _directory = directory;
        _ownsDirectory = ownsDirectory;
    }

    public AccountsSettings Settings { get; }

    public FakeTimeProvider Clock { get; }

    public Uri Address => new($"http://localhost:{_port}/");

    // Where its database and keys are, for a second server started over the same store (a restart
    // with another master key); the second leaves the directory to the first to delete.
    public string Directory => _directory;

    // The test's master key for households' secrets, unless a test configures another or none.
    public static readonly string MasterKey = Convert.ToBase64String(SealingKey.Generate().Export());

    public static async Task<AccountsServer> StartAsync(
        Func<AccountsSettings, AccountsSettings>? configure = null, string? directory = null,
        Action<IServiceCollection>? services = null)
    {
        var ownsDirectory = directory is null;
        directory ??= ServerDirectory.New("accounts");
        System.IO.Directory.CreateDirectory(directory);
        var clock = new FakeTimeProvider(StartedAt);
        AccountsSettings settings = null!;
        var (port, app) = await TestPort.StartWebAsync(async port =>
        {
            settings = new AccountsSettings
            {
                DatabasePath = Path.Combine(directory, "accounts.db"),
                PublicBaseUrl = $"http://localhost:{port}",
                AllowedOrigins = [$"http://localhost:{port}"],
                WebAuthn = new WebAuthnSettings { RelyingPartyId = "localhost" },
                HouseholdConfig = new HouseholdConfigSettings { MasterKey = MasterKey },
                // The suite's agent key, which every test signs its call tokens with (McpTestSecret).
                AgentKeysUrl = TestJwks.AgentUrl
            };
            settings = configure?.Invoke(settings) ?? settings;
            await FromTemplateAsync(settings.DatabasePath);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services.AddAccounts(settings, new AccountsClock(clock));
            services?.Invoke(builder.Services);
            // The model diff EF makes on every migration is asked once, by MigrationsMatchTheModelTests;
            // a store copied from the template has nothing left to migrate.
            builder.Services.ConfigureDbContext<AccountsDbContext>(options =>
                options.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
            var built = builder.Build();
            built.MapAccounts();
            return built;
        });
        return new AccountsServer(app, settings, clock, port, directory, ownsDirectory);
    }

    // Where every service's clock starts, so a server the test starts beside it (the apps server, which
    // verifies its assertions) can be handed a clock that agrees before the two can be told of each other.
    public static readonly DateTimeOffset StartedAt = new(2026, 10, 29, 9, 0, 0, TimeSpan.Zero);

    // A store migrated and seeded once per run, as the service prepares one at its first start, copied
    // for each server whose file does not exist yet: migrating a fresh SQLite file per test was the
    // suite's largest CPU cost. Each copy's home household gets an id of its own, because tests share
    // Redis, whose announcements and pub/sub name households by id and ignore the leased database.
    private static readonly Lazy<Task<byte[]>> _template = new(MigrateTemplateAsync);

    private static async Task FromTemplateAsync(string databasePath)
    {
        if (File.Exists(databasePath))
        {
            return;
        }

        await File.WriteAllBytesAsync(databasePath, await _template.Value);
        await using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        await connection.OpenAsync();
        await using var rekey = connection.CreateCommand();
        rekey.CommandText = """UPDATE "Tenants" SET "Id" = $id WHERE "IsHome" = 1""";
        rekey.Parameters.AddWithValue("$id", Tokens.NewId());
        (await rekey.ExecuteNonQueryAsync()).ShouldBe(1, "the template holds the home household");
    }

    private static async Task<byte[]> MigrateTemplateAsync()
    {
        var directory = ServerDirectory.New("accounts");
        System.IO.Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "accounts.db");
        try
        {
            var clock = new AccountsClock(new FakeTimeProvider(StartedAt));
            await using (var services = new ServiceCollection()
                             .AddAccountsCore(new AccountsSettings { DatabasePath = path }, clock)
                             .BuildServiceProvider())
            {
                await AccountsDatabase.PrepareAsync(
                    services.GetRequiredService<IDbContextFactory<AccountsDbContext>>(), clock.Time, CancellationToken.None);
            }

            SqliteConnection.ClearAllPools();
            return await File.ReadAllBytesAsync(path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    public T Service<T>() where T : notnull => _app.Services.GetRequiredService<T>();

    // A client that follows nothing and keeps no cookies, so each request says exactly what it carries.
    public HttpClient Client() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = Address };

    // A signed-in browser's requests without the browser: the session cookie, and the antiforgery
    // cookie and token the service's pages hand out, carried as a browser would carry them.
    public PageClient SignedIn(string session) => new(Client(), session);

    // The admin API as the chat client reaches it through the proxy: each request is first put to the
    // session check for the admin channel, as forward_auth does, and goes on carrying the four headers
    // it answered and the admin client's own header; a refusal by the check is the answer.
    public AdminClient Admin(string? session) => new(this, session);

    // A verifier of the assertions this service signs, as the agent and the apps will hold one: over
    // the keys the service publishes, fetched from it, on the service's clock.
    public TokenVerifier AssertionVerifier() =>
        new(TokenIssuers.Accounts, new JwksCache(ct => Client().GetStringAsync(InternalApi.JwksPath, ct), Clock), Clock);

    public Task<TokenVerification<IdentityClaims>> VerifyAssertionAsync(string? assertion) =>
        AssertionVerifier().VerifyAsync(assertion, TokenAudiences.Assertion);

    // The container's command, run as `docker exec accounts dotnet Accounts.dll <args>` runs it.
    // What the store holds on disk, the write-ahead log and shared memory included, as each file is
    // when read. SQLite removes the log when it checkpoints or the last connection closes, so a file
    // listed a moment ago may be gone by its read; a file that is gone holds nothing.
    public async Task<IReadOnlyList<(string File, byte[] Bytes)>> StoredFilesAsync()
    {
        var read = new List<(string, byte[])>();
        foreach (var file in System.IO.Directory.GetFiles(Settings.DataDirectory, Path.GetFileName(Settings.DatabasePath) + "*"))
        {
            try
            {
                read.Add((file, await File.ReadAllBytesAsync(file)));
            }
            catch (FileNotFoundException)
            {
            }
        }

        return read;
    }

    public Task<(int Exit, string Output)> RunAsync(params string[] args) => RunAsync(Settings, "", args);

    // The command with something on its input, as `docker exec -i accounts ... < file` hands it, and
    // with the settings it runs under — a container recreated with another master key, say.
    public async Task<(int Exit, string Output)> RunAsync(AccountsSettings settings, string input, params string[] args)
    {
        await using var output = new StringWriter();
        using var reader = new StringReader(input);
        var exit = await AccountsCommand.RunAsync(args, settings, new AccountsClock(Clock), reader, output, CancellationToken.None);
        return (exit, output.ToString());
    }

    public async Task<MintedLink> MintOperatorAsync(string name)
    {
        var (exit, output) = await RunAsync(AccountsCommand.MintLink, "--operator", "--name", name);
        exit.ShouldBe(0, output);
        return MintedLink.Parse(output);
    }

    public async Task<string> MintSessionAsync(string userId)
    {
        var (exit, output) = await RunAsync(AccountsCommand.MintSession, "--user", userId);
        exit.ShouldBe(0, output);
        return output.Trim();
    }

    public async Task<MintedTunnelCredential> MintTunnelCredentialAsync(string tenantId, string serverName)
    {
        var (exit, output) = await RunAsync(AccountsCommand.MintTunnelCredential, "--household", tenantId, "--server", serverName);
        exit.ShouldBe(0, output);
        return MintedTunnelCredential.Parse(output);
    }

    // What the proxy's forward_auth sends: a GET to the check carrying the browser's cookie and
    // Accept, and the original request's method, host and path in its forwarded headers.
    public Task<HttpResponseMessage> VerifyAsync(
        string? session, string method = "GET", string uri = "/", string accept = "text/html,application/xhtml+xml",
        string host = "assistants.example", string? role = null, string? channel = ChannelIds.SignalR)
    {
        var query = string.Join('&', new[] { ("role", role), ("channel", channel) }
            .Where(p => p.Item2 is not null)
            .Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2!)}"));
        var request = new HttpRequestMessage(HttpMethod.Get, query.Length == 0 ? "/accounts/verify" : $"/accounts/verify?{query}");
        request.Headers.Add("X-Forwarded-Method", method);
        request.Headers.Add("X-Forwarded-Uri", uri);
        request.Headers.Add("X-Forwarded-Host", host);
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie.Name}={session}");
        }

        return Client().SendAsync(request);
    }

    // A person the operator's command cannot make: a member of the home household, written straight
    // into the store as an owner's invite will write them — but with WebChat on unless asked, since most
    // tests' members chat.
    public async Task<string> SeedMemberAsync(string name, bool webChat = true)
    {
        await using var db = await Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        var home = await db.Tenants.SingleAsync(t => t.IsHome);
        var member = new User
        {
            Id = Tokens.NewId(), TenantId = home.Id, DisplayName = name, Role = Role.Member, UsesWebChat = webChat,
            CreatedAt = Clock.GetUtcNow()
        };
        db.Users.Add(member);
        await db.SaveChangesAsync();
        return member.Id;
    }

    // A household besides the home one, which nothing but the tenants admin will make: written straight
    // into the store, its id handed back.
    public async Task<string> SeedHouseholdAsync(string name)
    {
        await using var db = await Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        var household = new Tenant { Id = Tokens.NewId(), Name = name, CreatedAt = Clock.GetUtcNow() };
        db.Tenants.Add(household);
        await db.SaveChangesAsync();
        return household.Id;
    }

    // A second household and a person in it, which nothing but the Tenants phase's admin area makes:
    // written straight into the store, as the home's member above is.
    public async Task<(string TenantId, string UserId)> SeedHouseholdAsync(string name, string person)
    {
        await using var db = await Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        var household = new Tenant { Id = Tokens.NewId(), Name = name, CreatedAt = Clock.GetUtcNow() };
        var user = new User
        {
            Id = Tokens.NewId(), TenantId = household.Id, DisplayName = person, Role = Role.Owner, UsesWebChat = true,
            CreatedAt = Clock.GetUtcNow()
        };
        db.Tenants.Add(household);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (household.Id, user.Id);
    }

    // Somebody in a household besides the home one, as an owner's invite will write them.
    public async Task<string> SeedPersonAsync(string tenantId, string name, Role role = Role.Member, bool webChat = true)
    {
        await using var db = await Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        var person = new User
        {
            Id = Tokens.NewId(), TenantId = tenantId, DisplayName = name, Role = role, UsesWebChat = webChat,
            CreatedAt = Clock.GetUtcNow()
        };
        db.Users.Add(person);
        await db.SaveChangesAsync();
        return person.Id;
    }

    // Something changed behind the service's back, as another request of its own would.
    public async Task ChangeAsync(Func<AccountsDbContext, Task> change)
    {
        await using var db = await Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        await change(db);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        TestPort.Release(_port);
        SqliteConnection.ClearAllPools();
        if (_ownsDirectory)
        {
            System.IO.Directory.Delete(_directory, recursive: true);
        }
    }

    public sealed class AdminClient(AccountsServer server, string? session)
    {
        public Task<HttpResponseMessage> GetAsync(string path) => SendAsync(new HttpRequestMessage(HttpMethod.Get, path));

        public Task<HttpResponseMessage> PutAsync(string path, object body) =>
            SendAsync(new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body) });

        public Task<HttpResponseMessage> PostAsync(string path, object? body = null) =>
            SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) });

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, bool withAdminHeader = true)
        {
            var check = await server.VerifyAsync(
                session, request.Method.Method, request.RequestUri!.OriginalString, "application/json", channel: AppChannels.Admin);
            if (!check.IsSuccessStatusCode)
            {
                return check;
            }

            foreach (var header in ForwardedAccount.Headers)
            {
                request.Headers.Remove(header);
                request.Headers.Add(header, check.Headers.GetValues(header));
            }

            if (withAdminHeader)
            {
                request.Headers.Add(AdminProtocol.RequestHeader, AdminProtocol.RequestHeaderValue);
            }

            request.Headers.Add("Cookie", $"{SessionCookie.Name}={session}");
            return await server.Client().SendAsync(request);
        }
    }

    public sealed partial class PageClient(HttpClient client, string session)
    {
        private readonly Dictionary<string, string> _cookies = new() { [SessionCookie.Name] = session };

        public async Task<HttpResponseMessage> GetAsync(string path)
        {
            var response = await client.SendAsync(Request(HttpMethod.Get, path));
            Keep(response);
            return response;
        }

        public async Task<string> PageAsync(string path)
        {
            var response = await GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            return await response.Content.ReadAsStringAsync();
        }

        // Posts a form the way the page at `from` would: with the antiforgery token it rendered.
        public async Task<HttpResponseMessage> PostAsync(string from, string action, params (string Name, string Value)[] fields)
        {
            var page = await PageAsync(from);
            var token = AntiforgeryField().Match(page);
            token.Success.ShouldBeTrue("the page renders no antiforgery token");
            return await PostWithoutPageAsync(action, [(token.Groups["name"].Value, token.Groups["value"].Value), .. fields]);
        }

        public async Task<HttpResponseMessage> PostWithoutPageAsync(string action, params (string Name, string Value)[] fields)
        {
            var request = Request(HttpMethod.Post, action);
            request.Content = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)));
            var response = await client.SendAsync(request);
            Keep(response);
            return response;
        }

        private HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
            request.Headers.TryAddWithoutValidation("Accept", "text/html");
            return request;
        }

        private void Keep(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                return;
            }

            foreach (var pair in cookies.Select(c => c.Split(';')[0].Split('=', 2)).Where(p => p.Length == 2))
            {
                _cookies[pair[0]] = pair[1];
            }
        }

        [GeneratedRegex("""<input type="hidden" name="(?<name>[^"]+)" value="(?<value>[^"]+)">""")]
        private static partial Regex AntiforgeryField();
    }

    // Who a command says it made or minted for, in the words `mint-link` and `create-user` both use.
    public static (string UserId, string TenantId) ParseWho(string output)
    {
        var who = Who().Match(output);
        who.Success.ShouldBeTrue(output);
        return (who.Groups["user"].Value, who.Groups["tenant"].Value);
    }

    [GeneratedRegex(@"user (?<user>[0-9a-f]+), household (?<tenant>[0-9a-f]+)")]
    private static partial Regex Who();

    // What `mint-tunnel-credential` prints: the credential's id, and on a line of its own, last, the
    // credential, the only time it is shown.
    public sealed partial record MintedTunnelCredential(string Id, string Credential)
    {
        public static MintedTunnelCredential Parse(string output)
        {
            var id = CredentialId().Match(output);
            id.Success.ShouldBeTrue(output);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new MintedTunnelCredential(id.Groups["id"].Value, lines[^1]);
        }

        [GeneratedRegex(@"credential (?<id>[0-9a-f]{32})")]
        private static partial Regex CredentialId();
    }

    // What `mint-link` prints: who the link is for, and the link.
    public sealed record MintedLink(string UserId, string TenantId, Uri Url)
    {
        public string Token => Url.Segments[^1];

        public static MintedLink Parse(string output)
        {
            var (userId, tenantId) = ParseWho(output);
            var url = output.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith("http", StringComparison.Ordinal));
            return new MintedLink(userId, tenantId, new Uri(url));
        }
    }
}