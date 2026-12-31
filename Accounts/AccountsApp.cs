using Accounts.Admin;
using Accounts.Announcements;
using Accounts.Apps;
using Accounts.ChatGpt;
using Accounts.Configuration;
using Accounts.Internal;
using Accounts.Keys;
using Accounts.Links;
using Accounts.Mailboxes;
using Accounts.Members;
using Accounts.Pages;
using Accounts.Passkeys;
using Accounts.People;
using Accounts.Sessions;
using Accounts.Settings;
using Accounts.Signing;
using Accounts.Store;
using Accounts.Tunnels;
using Domain.Security;
using Domain.Security.Signing;
using Microsoft.AspNetCore.DataProtection;

namespace Accounts;

public static class AccountsApp
{
    // Every route sits under /accounts, because the proxy hands this service that path on the main
    // host as it is, and the session check is asked for at /accounts/verify.
    public const string PathBase = "/accounts";

    public static IServiceCollection AddAccounts(
        this IServiceCollection services, AccountsSettings settings, AccountsClock clock)
    {
        services
            .AddAccountsCore(settings, clock)
            .AddHostedService<AccountsDatabasePreparer>()
            .AddSingleton<CeremonyStore>()
            .AddSingleton<AppSignInCodes>()
            .AddScoped<PasskeyCeremonies>()
            .AddSingleton<PageGuard>()
            .AddSingleton<AccountPage>()
            .AddSingleton<HouseholdClock>()
            .AddSingleton<AdminLog>()
            .AddSingleton<HouseholdKeyChecks>()
            .AddSingleton<KeysAdmin>()
            .AddKeyProbes()
            .AddSingleton<ChatGptClient>()
            .AddSingleton<ChatGptPlans>()
            .AddSingleton<OutlookClient>()
            .AddSingleton<MailboxSignIns>()
            .AddSingleton<RunningAgent>()
            .AddSingleton<ConnectedServersClient>()
            .AddSingleton<AgentHolders>()
            .AddSingleton<HouseholdUsageClient>()
            .AddSingleton<HouseholdAppsClient>()
            .AddSingleton<AgentVersions>()
            // The admin API believes the assertion the proxy's session check signed for the admin
            // channel, which is this service's own: verified against its own keys, on its own clock,
            // with the skew every verifier forgives.
            .AddSingleton(sp => new AssertionVerifier(
                sp.GetRequiredService<SigningKeyStore>(), clock.Time, settings.Mcp.TokenVerification,
                sp.GetService<ILogger<AssertionVerifier>>()))
            // Host-only and under /accounts, unlike the session cookie: it is this service's alone,
            // and a sibling host under the parent domain never receives it. Not marked Secure:
            // TLS ends at the proxy, so no request here is https, and antiforgery refuses to issue
            // an always-secure cookie on a plain one. The cookie opens nothing by itself; a form's
            // token is sealed with this service's data-protection keys.
            .AddAntiforgery(antiforgery =>
            {
                antiforgery.Cookie.Name = "ziggurat_antiforgery";
                antiforgery.Cookie.Path = PathBase;
            })
            .AddFido2(fido2 =>
            {
                fido2.RPID = settings.WebAuthn.RelyingPartyId;
                fido2.RPName = settings.WebAuthn.RelyingPartyName;
                fido2.Origins = settings.AllowedOrigins.Select(o => o.TrimEnd('/')).ToHashSet();
            });
        services.AddHttpClient(ChatGptClient.ClientName).RemoveAllLoggers();
        services.AddHttpClient(OutlookClient.ClientName).RemoveAllLoggers();
        // Beside the store, in the volume, so a restart leaves the pages' open forms valid.
        services.AddDataProtection().PersistKeysToFileSystem(
            new DirectoryInfo(Path.Combine(settings.DataDirectory, "keys")));
        return services;
    }

    // What the commands share with the server: the store and the operations on it, without the web.
    public static IServiceCollection AddAccountsCore(
        this IServiceCollection services, AccountsSettings settings, AccountsClock clock) =>
        services
            .AddSingleton(settings)
            .AddSingleton(clock)
            .AddAccountsStore(settings)
            .AddSingleton<SessionStore>()
            .AddSingleton<LinkStore>()
            .AddSingleton<TelegramLinks>()
            .AddSingleton<PasskeyStore>()
            .AddSingleton<MemberStore>()
            .AddSingleton<PersonStore>()
            .AddSingleton<HouseholdImporter>()
            .AddSingleton<AccountsRedis>()
            .AddSingleton<RedisAnnouncer>()
            .AddSingleton<HouseholdSchedules>()
            .AddSingleton<TunnelRevocationPublisher>()
            .AddSingleton<SessionEndings>()
            .AddSingleton<TunnelCredentialStore>()
            // Opened when first asked rather than here, so a command that signs nothing never
            // writes a key; the server's first assertion or JWKS request generates it.
            .AddSingleton(_ => SigningKeyStore.Open(settings.SigningKeys))
            .AddSingleton<Assertions>()
            // Built here rather than when first asked, so a malformed master key stops the service and
            // every command before anything is read.
            .AddSingleton(new HouseholdDataKeys(settings))
            .AddSingleton<HouseholdConfigStore>()
            .AddSingleton<OneChangeAtATime>()
            .AddSingleton<HouseholdProofs>()
            .AddHttpClient();

    public static WebApplication MapAccounts(this WebApplication app)
    {
        ChangesRunToTheirEnd(app);
        AdminApi.UseGate(app);
        var accounts = app.MapGroup(PathBase);
        SessionCheck.Map(accounts);
        SignedInPerson.Map(accounts);
        AccountsPages.Map(accounts);
        AccountPage.Map(accounts);
        MailboxPages.Map(accounts);
        MembersPage.Map(accounts);
        AppSignInRoute.Map(accounts);
        PasskeyEndpoints.Map(accounts);
        AdminApi.Map(accounts);
        InternalApi.Map(accounts);
        return app;
    }

    // A change is saved, then told to whoever keeps what it changed, then recorded: stopped between two of them
    // because its page went away, it would stand untold. Before the routes, which bind the request's token.
    private static void ChangesRunToTheirEnd(IApplicationBuilder app) =>
        app.Use((http, next) =>
        {
            if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            {
                http.RequestAborted = CancellationToken.None;
            }

            return next(http);
        });
}