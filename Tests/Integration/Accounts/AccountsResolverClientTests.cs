using Accounts.Apps;
using Accounts.Links;
using Accounts.Sessions;
using Accounts.Store;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Security;
using Infrastructure.Clients.Accounts;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

// The client every channel server asks the accounts service through, against the service itself:
// an identity nobody holds is nobody, which a channel refuses or treats as a guest, while a call the
// service could not answer is a failure the caller must not mistake for nobody.
public class AccountsResolverClientTests
{
    // One credential every caller shares, as a host run's local secret is, so the client is asked
    // about each channel's endpoints here; which caller may ask what is InternalCallersTests'.
    private const string Credential = "local-mcp-secret";

    // The assertion is what the channel carries on the turn and what the agent believes, so it has
    // to verify against the service's keys and name the person on the channel asked about.
    [Fact]
    public async Task AnAccountsId_ResolvesToTheAccountItsNameAndAnAssertionOfIt()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");

        var resolved = await ClientFor(server, Credential).ResolveAsync("voice", fran.UserId, CancellationToken.None);

        resolved.ShouldNotBeNull().Account.ShouldBe(new Account(fran.TenantId, fran.UserId));
        resolved.DisplayName.ShouldBe("Fran");
        var claims = (await server.VerifyAssertionAsync(resolved.Assertion)).Claims.ShouldNotBeNull();
        claims.Account.ShouldBe(new Account(fran.TenantId, fran.UserId));
        claims.ChannelId.ShouldBe("voice");
    }

    // The chat hub's turns: the person a live session is, signed afresh, and nobody once it is
    // revoked — a revocation the hub must tell apart from an outage, which throws.
    [Fact]
    public async Task ALiveSession_IsItsPerson_AndARevokedOneIsNobody()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var sessions = server.Service<SessionStore>();
        var phone = (await sessions.IssueAsync(fran.UserId, null, "phone", CancellationToken.None))!;
        var client = ClientFor(server, Credential);

        var live = await client.SessionAsync(fran.UserId, phone.Id, CancellationToken.None);
        await sessions.RevokeAsync(fran.UserId, phone.Id, CancellationToken.None);
        var revoked = await client.SessionAsync(fran.UserId, phone.Id, CancellationToken.None);

        live.ShouldNotBeNull().Account.ShouldBe(new Account(fran.TenantId, fran.UserId));
        live.DisplayName.ShouldBe("Fran");
        (await server.VerifyAssertionAsync(live.Assertion)).Claims.ShouldNotBeNull().SessionId.ShouldBe(phone.Id);
        revoked.ShouldBeNull();
        await Should.ThrowAsync<HttpRequestException>(
            () => ClientFor(server, "wrong").SessionAsync(fran.UserId, phone.Id, CancellationToken.None));
    }

    // Sugary asks after a session on its own channel, even holding one credential with the chat hub (a host
    // run's): asked on the hub's, a person WebChat is off for would be nobody, and their phones forgotten.
    [Fact]
    public async Task AClientNamingItsSessionsChannel_IsAnsweredOnIt_ForSomebodyTheChatRefuses()
    {
        await using var server = await StartAsync(new() { ["mcp-sugary"] = Credential });
        await server.MintOperatorAsync("Fran");
        var laura = await server.SeedMemberAsync("Laura", webChat: false);
        var phone = (await server.Service<SessionStore>().IssueAsync(laura, null, "phone", CancellationToken.None))!;

        var sugarys = await new AccountsResolverClient(new HttpClient { BaseAddress = server.Address }, Credential, ChannelIds.Sugary)
            .SessionAsync(laura, phone.Id, CancellationToken.None);
        var hubs = await ClientFor(server, Credential).SessionAsync(laura, phone.Id, CancellationToken.None);

        (await server.VerifyAssertionAsync(sugarys.ShouldNotBeNull().Assertion)).Claims.ShouldNotBeNull()
            .ChannelId.ShouldBe(ChannelIds.Sugary);
        hubs.ShouldBeNull();
    }

    // The session lookup still answers for a suspended household (the agent words that refusal), so
    // whoever acts on the answer with no session check in front of it has to be told.
    [Fact]
    public async Task ALiveSession_SaysWhetherItsHouseholdIsSuspended()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var sessions = server.Service<SessionStore>();
        var phone = (await sessions.IssueAsync(fran.UserId, null, "phone", CancellationToken.None))!;
        var client = ClientFor(server, Credential);

        var running = await client.SessionAsync(fran.UserId, phone.Id, CancellationToken.None);
        await using (var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync())
        {
            await db.Tenants.ExecuteUpdateAsync(t => t.SetProperty(x => x.SuspendedAt, server.Clock.GetUtcNow()));
        }

        var suspended = await client.SessionAsync(fran.UserId, phone.Id, CancellationToken.None);

        running.ShouldNotBeNull().HouseholdSuspended.ShouldBeFalse();
        suspended.ShouldNotBeNull().HouseholdSuspended.ShouldBeTrue();
    }

    // A satellite's speaker nobody recognised is still somebody: the household's guest, signed.
    [Fact]
    public async Task TheHouseholdsGuest_IsSignedForASatellite()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");

        var guest = await ClientFor(server, Credential).GuestAsync("voice", CancellationToken.None);

        guest.TenantId.ShouldBe(fran.TenantId);
        var claims = (await server.VerifyAssertionAsync(guest.Assertion)).Claims.ShouldNotBeNull();
        claims.IsGuest.ShouldBeTrue();
        claims.TenantId.ShouldBe(fran.TenantId);
        claims.ChannelId.ShouldBe("voice");
    }

    [Fact]
    public async Task AnIdentityNobodyHolds_IsNobody()
    {
        await using var server = await StartAsync();

        var resolved = await ClientFor(server, Credential).ResolveAsync("telegram", "123456789", CancellationToken.None);

        resolved.ShouldBeNull();
    }

    [Fact]
    public async Task ARefusedCredential_IsAFailureNotNobody()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");

        await Should.ThrowAsync<HttpRequestException>(
            () => ClientFor(server, "wrong").ResolveAsync("voice", fran.UserId, CancellationToken.None));
    }

    // The Telegram bot's calls, through the same client: what a person sending the bot a code, or
    // asking for a web link, or an owner binding a group, is answered by.
    [Fact]
    public async Task AnInviteRedeemedInTelegram_IsThePersonItCreated_AndThenRefused()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        // An owner's, whose chat is on from the start: a member's is AMemberWithoutWebChat_….
        var invite = await server.Service<LinkStore>().MintInviteAsync(fran.TenantId, fran.UserId, "Laura", Role.Owner, CancellationToken.None);
        var client = ClientFor(server, Credential);

        var redeemed = await client.RedeemStartAsync(5_550_001, invite.Token, CancellationToken.None);

        redeemed.Outcome.ShouldBe(TelegramStartOutcome.Invited);
        redeemed.Account.ShouldNotBeNull().DisplayName.ShouldBe("Laura");
        redeemed.Account.Account.TenantId.ShouldBe(fran.TenantId);
        // The person it made is let straight in, so the answer vouches for them on Telegram too.
        var claims = (await server.VerifyAssertionAsync(redeemed.Account.Assertion)).Claims.ShouldNotBeNull();
        claims.Account.ShouldBe(redeemed.Account.Account);
        claims.ChannelId.ShouldBe("telegram");
        (await client.ResolveAsync("telegram", "5550001", CancellationToken.None)).ShouldNotBeNull()
            .Account.ShouldBe(redeemed.Account.Account);
        (await client.RedeemStartAsync(5_550_002, invite.Token, CancellationToken.None))
            .ShouldBe(new TelegramStart(TelegramStartOutcome.CodeRefused));
    }

    // A member whose WebChat is off is linked and named, never vouched for on Telegram: neither the
    // redemption nor a resolution is a person, and a resolution is no stranger either.
    [Fact]
    public async Task AMemberWithoutWebChat_IsLinkedByName_AndThenRefusedAsWebChatOff()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var invite = await server.Service<LinkStore>().MintInviteAsync(fran.TenantId, fran.UserId, "Laura", Role.Member, CancellationToken.None);
        var client = ClientFor(server, Credential);

        var redeemed = await client.RedeemStartAsync(5_550_001, invite.Token, CancellationToken.None);

        redeemed.ShouldBe(new TelegramStart(TelegramStartOutcome.Invited, WebChatOffName: "Laura"));
        await Should.ThrowAsync<WebChatOffException>(() => client.ResolveAsync("telegram", "5550001", CancellationToken.None));
    }

    [Fact]
    public async Task ALinkCodeForATelegramSomebodyHolds_IsTaken()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var laura = await server.SeedMemberAsync("Laura");
        var links = server.Service<LinkStore>();
        var client = ClientFor(server, Credential);
        var frans = await links.MintTelegramCodeAsync(fran.TenantId, fran.UserId, CancellationToken.None);
        (await client.RedeemStartAsync(5_550_001, frans.Code, CancellationToken.None)).Outcome.ShouldBe(TelegramStartOutcome.Linked);
        var lauras = await links.MintTelegramCodeAsync(fran.TenantId, laura, CancellationToken.None);

        var taken = await client.RedeemStartAsync(5_550_001, lauras.Code, CancellationToken.None);

        taken.ShouldBe(new TelegramStart(TelegramStartOutcome.TelegramTaken));
    }

    [Fact]
    public async Task AWebLink_IsMintedForALinkedPersonAndNobodyElse()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var laura = await server.SeedMemberAsync("Laura");
        var client = ClientFor(server, Credential);
        var code = await server.Service<LinkStore>().MintTelegramCodeAsync(fran.TenantId, laura, CancellationToken.None);
        await client.RedeemStartAsync(5_550_001, code.Code, CancellationToken.None);

        var minted = await client.MintWebLinkAsync(5_550_001, CancellationToken.None);

        minted.Outcome.ShouldBe(TelegramWebLinkOutcome.Minted);
        minted.Url.ShouldNotBeNull().AbsolutePath.ShouldStartWith("/accounts/enroll/");
        minted.ExpiresAt.ShouldBe(server.Clock.GetUtcNow().AddDays(7));
        (await client.MintWebLinkAsync(5_550_002, CancellationToken.None))
            .ShouldBe(new TelegramWebLink(TelegramWebLinkOutcome.NotLinked));
    }

    [Fact]
    public async Task AGroupBoundByAnOwnersCode_IsTheHouseholds()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var client = ClientFor(server, Credential);
        var code = await server.Service<LinkStore>().MintGroupCodeAsync(fran.TenantId, fran.UserId, CancellationToken.None);
        (await client.GroupTenantAsync(-100_123, CancellationToken.None)).ShouldBeNull();

        var bound = await client.BindGroupAsync(-100_123, code.Code, CancellationToken.None);

        bound.ShouldBe(new TelegramBind(TelegramBindOutcome.Bound, fran.TenantId));
        (await client.GroupTenantAsync(-100_123, CancellationToken.None)).ShouldBe(fran.TenantId);
        (await client.BindGroupAsync(-100_456, code.Code, CancellationToken.None))
            .ShouldBe(new TelegramBind(TelegramBindOutcome.CodeRefused));
    }

    [Fact]
    public async Task APersonsTelegram_IsFoundByTheirAccount()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var laura = await server.SeedMemberAsync("Laura");
        var client = ClientFor(server, Credential);
        var code = await server.Service<LinkStore>().MintTelegramCodeAsync(fran.TenantId, laura, CancellationToken.None);
        await client.RedeemStartAsync(5_550_001, code.Code, CancellationToken.None);

        (await client.TelegramIdOfAsync(new Account(fran.TenantId, laura), CancellationToken.None)).ShouldBe(5_550_001);
        (await client.TelegramIdOfAsync(new Account(fran.TenantId, fran.UserId), CancellationToken.None)).ShouldBeNull();
    }

    // A suspended household's people are neither somebody, whom a channel would vouch for, nor nobody,
    // whom Telegram would ask for an invite: the client says suspended, for every way in.
    [Fact]
    public async Task ASuspendedHouseholdsPeopleAndGuest_AreSaidToBeSuspended()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var (casa, ana) = await server.SeedHouseholdAsync("Casa", "Ana");
        var client = ClientFor(server, Credential);
        var code = await server.Service<LinkStore>().MintTelegramCodeAsync(casa, ana, CancellationToken.None);
        await client.RedeemStartAsync(5_550_001, code.Code, CancellationToken.None);
        var invite = await server.Service<LinkStore>().MintInviteAsync(casa, ana, "Luis", Role.Member, CancellationToken.None);
        await using (var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync())
        {
            await db.Tenants.ExecuteUpdateAsync(t => t.SetProperty(x => x.SuspendedAt, server.Clock.GetUtcNow()));
        }

        await Should.ThrowAsync<HouseholdSuspendedException>(() => client.ResolveAsync("voice", ana, CancellationToken.None));
        await Should.ThrowAsync<HouseholdSuspendedException>(() => client.ResolveAsync("telegram", "5550001", CancellationToken.None));
        await Should.ThrowAsync<HouseholdSuspendedException>(() => client.GuestAsync("voice", CancellationToken.None));
        (await client.RedeemStartAsync(5_550_002, invite.Token, CancellationToken.None)).Outcome
            .ShouldBe(TelegramStartOutcome.Suspended);
        (await client.MintWebLinkAsync(5_550_001, CancellationToken.None)).Outcome.ShouldBe(TelegramWebLinkOutcome.Suspended);
        fran.TenantId.ShouldNotBe(casa);
    }

    [Fact]
    public async Task ARefusedCredential_IsAFailureForTelegramsCallsToo()
    {
        await using var server = await StartAsync();
        var client = ClientFor(server, "wrong");

        await Should.ThrowAsync<HttpRequestException>(() => client.RedeemStartAsync(1, "code", CancellationToken.None));
        await Should.ThrowAsync<HttpRequestException>(() => client.MintWebLinkAsync(1, CancellationToken.None));
        await Should.ThrowAsync<HttpRequestException>(() => client.BindGroupAsync(-1, "code", CancellationToken.None));
        await Should.ThrowAsync<HttpRequestException>(() => client.GroupTenantAsync(-1, CancellationToken.None));
        await Should.ThrowAsync<HttpRequestException>(() =>
            client.TelegramIdOfAsync(new Account("home", "fran"), CancellationToken.None));
    }

    // The apps server's two questions: the code a browser brought back to an app's origin, which is
    // its session's person once and for that origin alone, and the same session renewed on `apps`
    // (asked by name, since this one credential is the chat hub's too) until it is revoked.
    [Fact]
    public async Task TheAppsServer_RedeemsACodeOnce_AndRenewsItsSessionOnApps_UntilItIsRevoked()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var sessions = server.Service<SessionStore>();
        var phone = (await sessions.IssueAsync(fran.UserId, null, "phone", CancellationToken.None))!;
        const string origin = "https://glucose-k3x9p2.apps.example";
        var code = server.Service<AppSignInCodes>()
            .Issue(new AppSignInCode(origin, fran.UserId, phone.Id));
        var client = ClientFor(server, Credential);

        var redeemed = await client.RedeemAsync(code, origin, CancellationToken.None);
        var again = await client.RedeemAsync(code, origin, CancellationToken.None);
        var renewed = await client.RenewAsync(fran.UserId, phone.Id, CancellationToken.None);
        await sessions.RevokeAsync(fran.UserId, phone.Id, CancellationToken.None);
        var revoked = await client.RenewAsync(fran.UserId, phone.Id, CancellationToken.None);

        redeemed.ShouldNotBeNull().Account.ShouldBe(new Account(fran.TenantId, fran.UserId));
        var claims = (await server.VerifyAssertionAsync(redeemed.Assertion)).Claims.ShouldNotBeNull();
        claims.ChannelId.ShouldBe(AppChannels.Apps);
        claims.SessionId.ShouldBe(phone.Id);
        again.ShouldBeNull();
        (await server.VerifyAssertionAsync(renewed.ShouldNotBeNull().Assertion)).Claims.ShouldNotBeNull().ChannelId
            .ShouldBe(AppChannels.Apps);
        revoked.ShouldBeNull();
        await Should.ThrowAsync<HttpRequestException>(() => ClientFor(server, "wrong").RedeemAsync(code, origin, CancellationToken.None));
        await Should.ThrowAsync<HttpRequestException>(() => ClientFor(server, "wrong").RenewAsync(fran.UserId, phone.Id, CancellationToken.None));
    }

    private static Task<AccountsServer> StartAsync(Dictionary<string, string>? alsoCalling = null) =>
        AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string>(alsoCalling ?? [])
            {
                ["mcp-channel-signalr"] = Credential, ["mcp-channel-telegram"] = Credential, ["mcp-channel-voice"] = Credential,
                ["mcp-apps"] = Credential
            },
            AppsDomain = "apps.example"
        });

    private static AccountsResolverClient ClientFor(AccountsServer server, string credential) =>
        new(new HttpClient { BaseAddress = server.Address }, credential);
}