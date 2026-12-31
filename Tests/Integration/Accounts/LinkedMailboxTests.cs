using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Accounts.Settings;
using Domain.Contracts;
using Domain.DTOs.Mail;
using Domain.Exceptions;
using Domain.Security;
using Domain.Security.Sealing;
using Infrastructure.Clients.Accounts;
using Microsoft.AspNetCore.WebUtilities;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

// A person links their Outlook mailbox from their account page: they sign in on Microsoft's page and come back, the
// sign-in is kept sealed for them and kept alive here, and the mail server alone is lent a token at a time.
public partial class LinkedMailboxTests : IAsyncLifetime
{
    private const string Account = "/accounts/account";
    private const string Start = Account + "/mailboxes/outlook/start";
    private const string MailCredential = "mail-credential";

    private FakeOutlook _outlook = null!;

    public async Task InitializeAsync() => _outlook = await FakeOutlook.StartAsync();

    public async Task DisposeAsync() => await _outlook.DisposeAsync();

    [Fact]
    public async Task AMemberWhoContinuesWithMicrosoft_ComesBackToALineNamingTheMailbox()
    {
        await using var server = await StartAsync();
        var (household, userId, ana) = await MemberAsync(server);
        (await ana.PageAsync(Account)).ShouldContain("Not linked");

        var microsoft = await StartedAsync(ana);
        var back = await ana.GetAsync(Local(_outlook.Approve(microsoft)));

        var asked = QueryHelpers.ParseQuery(new Uri(microsoft).Query);
        asked["client_id"].ToString().ShouldBe(FakeOutlook.ClientId);
        asked["redirect_uri"].ToString().ShouldBe($"{server.Settings.PublicBaseUrl}/accounts/account/mailboxes/outlook/callback");
        asked["prompt"].ToString().ShouldBe("select_account");
        asked["code_challenge_method"].ToString().ShouldBe("S256");
        asked["scope"].ToString().Split(' ').ShouldBe(
        [
            "offline_access", "openid", "profile", "email", "Mail.ReadWrite", "Mail.Send", "MailboxSettings.ReadWrite", "Contacts.ReadWrite"
        ], ignoreOrder: true);
        back.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        back.Headers.Location!.ToString().ShouldBe("/accounts/account#mailboxes");
        Row(await ana.PageAsync(Account)).ShouldSatisfyAllConditions(
            row => row.ShouldContain("ana@outlook.example"),
            row => row.ShouldContain(">Linked<"));
        var linked = (await LinkedAsync(server)).ShouldHaveSingleItem();
        linked.ShouldBe(new LinkedMailbox(linked.Id, household, userId, MailProviders.Outlook, "ana@outlook.example"));
    }

    [Fact]
    public async Task WithNoAppRegistered_ThePageOffersNoMailbox_AndNothingStarts()
    {
        await using var server = await StartAsync(outlook: new OutlookSettings());
        var (_, _, ana) = await MemberAsync(server);

        (await ana.PageAsync(Account)).ShouldNotContain("mailboxes");

        (await ana.GetAsync(Start)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // The app that opened the account page is where Back still leads after the trip to Microsoft.
    [Fact]
    public async Task ComingBack_KeepsTheWayBackToTheApp()
    {
        await using var server = await StartAsync();
        var (_, _, ana) = await MemberAsync(server);
        var app = Uri.EscapeDataString($"{server.Settings.PublicBaseUrl}/sugary");

        var back = await ana.GetAsync(Local(_outlook.Approve(await StartedAsync(ana, $"?returnUrl={app}"))));

        back.Headers.Location!.ToString().ShouldBe($"/accounts/account?returnUrl={app}#mailboxes");
    }

    [Fact]
    public async Task DeclinedAtMicrosoft_ItSaysSo_AndLinksNothing()
    {
        await using var server = await StartAsync();
        var (_, _, ana) = await MemberAsync(server);
        var microsoft = await StartedAsync(ana);

        (await RefusedAsync(ana, FakeOutlook.Decline(microsoft))).ShouldContain("declined");

        // Declining ended the attempt, so allowing it afterwards links nothing either.
        (await RefusedAsync(ana, _outlook.Approve(microsoft))).ShouldContain("another attempt");
        (await LinkedAsync(server)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAttemptLeftTooLong_HasExpired_AndLinksNothing()
    {
        await using var server = await StartAsync();
        var (_, _, ana) = await MemberAsync(server);
        var address = _outlook.Approve(await StartedAsync(ana));
        server.Clock.Advance(TimeSpan.FromMinutes(16));

        (await RefusedAsync(ana, address)).ShouldContain("expired");

        (await LinkedAsync(server)).ShouldBeEmpty();
    }

    // Somebody else's answer, or one of an attempt before the newest: opened by whoever is signed in here, it would
    // file another's mailbox under their name.
    [Fact]
    public async Task AnAnswerForAnotherAttempt_LinksNothing()
    {
        await using var server = await StartAsync();
        var (household, _, ana) = await MemberAsync(server);
        var bruno = server.SignedIn(await server.MintSessionAsync(await server.SeedPersonAsync(household, "Bruno")));
        var brunos = _outlook.Approve(await StartedAsync(bruno), "bruno@outlook.example");
        (await RefusedAsync(ana, brunos)).ShouldContain("another attempt");
        var older = _outlook.Approve(await StartedAsync(ana));
        await StartedAsync(ana);

        (await RefusedAsync(ana, older)).ShouldContain("another attempt");

        (await LinkedAsync(server)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("scope", "did not allow")]
    [InlineData("nonce", "does not say whose")]
    [InlineData("issuer", "does not say whose")]
    [InlineData("code", "did not finish")]
    [InlineData("away", "could not be reached")]
    public async Task ASignInThatDoesNotHold_LinksNothing(string wrong, string said)
    {
        await using var server = await StartAsync();
        var (_, _, ana) = await MemberAsync(server);
        var address = _outlook.Approve(await StartedAsync(ana), nonce: wrong == "nonce" ? "other" : null);
        switch (wrong)
        {
            case "scope":
                _outlook.Scope = "openid profile email Mail.ReadWrite";
                break;
            case "issuer":
                _outlook.Issuer = "https://elsewhere.example";
                break;
            case "code":
                address = address.Replace("code=code-", "code=other-");
                break;
            case "away":
                _outlook.Refusing = (HttpStatusCode.ServiceUnavailable, "down");
                break;
        }

        (await RefusedAsync(ana, address)).ShouldContain(said);

        (await LinkedAsync(server)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheMailServer_IsLentAToken_RefreshedBeforeItExpires()
    {
        await using var server = await StartAsync();
        var (mailbox, _) = await LinkAsync(server);

        var first = await LentAsync(server, mailbox);
        server.Clock.Advance(TimeSpan.FromMinutes(50));
        (await LentAsync(server, mailbox)).Token!.AccessToken.ShouldBe("outlook-access-1");
        server.Clock.Advance(TimeSpan.FromMinutes(6));
        var second = await LentAsync(server, mailbox);

        first.Provider.ShouldBe(MailProviders.Outlook);
        first.Token.ShouldBe(new MailboxToken("outlook-access-1", 3599));
        second.Token.ShouldBe(new MailboxToken("outlook-access-2", 3599));
        first.ToString().ShouldNotContain("outlook-access-1");
        _outlook.Refreshed.ShouldBe(["outlook-refresh-1"]);
    }

    // Each refresh replaces the refresh token, so two at once could leave the spent one stored.
    // The client the mail server asks with: what it is lent, why it is not, and an outage told from both.
    [Fact]
    public async Task TheMailServersClient_TellsATokenFromARefusal_AndFromAnOutage()
    {
        await using var server = await StartAsync();
        var (mailbox, ana) = await LinkAsync(server);
        var client = new LinkedMailboxesClient(new HttpClient { BaseAddress = server.Address }, MailCredential);

        (await client.AllAsync(CancellationToken.None)).ShouldBe([mailbox]);
        (await client.AccessAsync(Query(mailbox), CancellationToken.None)).Token.ShouldBe(new MailboxToken("outlook-access-1", 3599));

        _outlook.Revoke();
        var ended = await Should.ThrowAsync<MailboxRefusedException>(() => client.AccessAsync(
            Query(mailbox, MailboxToken.FingerprintOf("outlook-access-1")), CancellationToken.None));
        ended.Reason.ShouldBe(MailboxRefusal.Ended);
        await Should.ThrowAsync<AccountsUnavailableException>(() =>
            new LinkedMailboxesClient(new HttpClient { BaseAddress = server.Address }, "wrong").AllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ManyAskingAtOnce_RefreshOnce()
    {
        await using var server = await StartAsync();
        var (mailbox, _) = await LinkAsync(server);
        server.Clock.Advance(TimeSpan.FromHours(2));

        var lent = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => LentAsync(server, mailbox)));

        lent.Select(l => l.Token!.AccessToken).Distinct().ShouldBe(["outlook-access-2"]);
        _outlook.Refreshed.ShouldBe(["outlook-refresh-1"]);
    }

    [Fact]
    public async Task ATokenOutlookRefused_IsReplaced_AndOneAlreadyReplacedIsNotAgain()
    {
        await using var server = await StartAsync();
        var (mailbox, _) = await LinkAsync(server);
        var refused = MailboxToken.FingerprintOf("outlook-access-1");

        (await LentAsync(server, mailbox, refused)).Token!.AccessToken.ShouldBe("outlook-access-2");
        (await LentAsync(server, mailbox, refused)).Token!.AccessToken.ShouldBe("outlook-access-2");

        _outlook.Refreshed.ShouldBe(["outlook-refresh-1"]);
    }

    [Fact]
    public async Task ASignInMicrosoftEnded_ReadsAsNeedingToBeLinkedAgain_AndLinkingItAgainMendsIt()
    {
        await using var server = await StartAsync();
        var (mailbox, ana) = await LinkAsync(server);
        _outlook.Revoke();
        server.Clock.Advance(TimeSpan.FromHours(2));

        (await RefusalAsync(server, mailbox)).ShouldBe(MailboxRefusal.Ended);

        server.Clock.Advance(TimeSpan.FromHours(3));
        Row(await ana.PageAsync(Account)).ShouldSatisfyAllConditions(
            row => row.ShouldContain("ana@outlook.example"),
            row => row.ShouldContain("Link again"),
            row => row.ShouldContain("3 hours ago"),
            row => row.ShouldNotContain(">Linked<"));
        (await LinkedAsync(server)).ShouldHaveSingleItem().Ended.ShouldBeTrue();
        _outlook.Refreshed.Count.ShouldBe(1);
        (await RefusalAsync(server, mailbox)).ShouldBe(MailboxRefusal.Ended);
        _outlook.Refreshed.Count.ShouldBe(1, "a sign-in that is over is not asked about again");

        await ana.GetAsync(Local(_outlook.Approve(await StartedAsync(ana))));

        (await LinkedAsync(server)).ShouldBe([mailbox], "the same mailbox, with all that was kept of it");
        (await LentAsync(server, mailbox)).Token.ShouldNotBeNull();
        Row(await ana.PageAsync(Account)).ShouldContain(">Linked<");
    }

    // Nothing is forgotten for an outage, or for an app secret that ran out, which no person linking again would mend.
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "down")]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""")]
    public async Task WhileMicrosoftCannotAnswer_ThePageSaysSinceWhen_AndNothingIsForgotten(HttpStatusCode status, string body)
    {
        await using var server = await StartAsync();
        var (mailbox, ana) = await LinkAsync(server);
        _outlook.Refusing = (status, body);
        server.Clock.Advance(TimeSpan.FromMinutes(57));
        (await LentAsync(server, mailbox)).Token!.AccessToken.ShouldBe("outlook-access-1");
        Row(await ana.PageAsync(Account)).ShouldContain(">Linked<");
        server.Clock.Advance(TimeSpan.FromMinutes(10));

        (await AskAsync(server, mailbox)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        server.Clock.Advance(TimeSpan.FromHours(3));
        (await AskAsync(server, mailbox)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

        Row(await ana.PageAsync(Account)).ShouldSatisfyAllConditions(
            row => row.ShouldContain("Not answering"),
            row => row.ShouldContain("3 hours ago"),
            row => row.ShouldNotContain(">Linked<"));
        _outlook.Refusing = null;
        (await LentAsync(server, mailbox)).Token!.AccessToken.ShouldBe("outlook-access-2");
        Row(await ana.PageAsync(Account)).ShouldContain(">Linked<");
    }

    [Fact]
    public async Task Unlinked_NothingOfItIsKeptOrLent()
    {
        await using var server = await StartAsync();
        var (mailbox, ana) = await LinkAsync(server);

        var answer = await ana.PostAsync(Account, $"{Account}/mailboxes/{mailbox.Id}/unlink");

        answer.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        Row(await ana.PageAsync(Account)).ShouldSatisfyAllConditions(
            row => row.ShouldNotContain("ana@outlook.example"),
            row => row.ShouldContain("Not linked"));
        (await LinkedAsync(server)).ShouldBeEmpty();
        (await RefusalAsync(server, mailbox)).ShouldBe(MailboxRefusal.NotLinked);
    }

    [Fact]
    public async Task APersonLinksSeveral_AndUnlinksTheirOwnAlone()
    {
        await using var server = await StartAsync();
        var (mailbox, ana) = await LinkAsync(server);
        await ana.GetAsync(Local(_outlook.Approve(await StartedAsync(ana), "work@outlook.example")));
        var bruno = server.SignedIn(await server.MintSessionAsync(await server.SeedPersonAsync(mailbox.HouseholdId, "Bruno")));

        var answer = await bruno.PostAsync(Account, $"{Account}/mailboxes/{mailbox.Id}/unlink");

        answer.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await LinkedAsync(server)).Select(m => m.Address).ShouldBe(["ana@outlook.example", "work@outlook.example"], ignoreOrder: true);
        (await bruno.PageAsync(Account)).ShouldNotContain("outlook.example");
    }

    [Fact]
    public async Task ATokenIsLent_OnlyForThePersonAndHouseholdItsMailboxIsOf()
    {
        await using var server = await StartAsync();
        var (mailbox, _) = await LinkAsync(server);
        var bruno = await server.SeedPersonAsync(mailbox.HouseholdId, "Bruno");
        var (elsewhere, _) = await server.SeedHouseholdAsync("Elsewhere", "Eva");

        (await RefusalAsync(server, mailbox with { UserId = bruno })).ShouldBe(MailboxRefusal.NotLinked);
        (await RefusalAsync(server, mailbox with { HouseholdId = elsewhere })).ShouldBe(MailboxRefusal.NotLinked);
    }

    [Theory]
    [InlineData("agent-credential", HttpStatusCode.Forbidden)]
    [InlineData("sugary-credential", HttpStatusCode.Forbidden)]
    [InlineData("nobodys", HttpStatusCode.Unauthorized)]
    public async Task NoOtherCaller_IsLentAToken_OrToldWhoLinkedWhat(string credential, HttpStatusCode refused)
    {
        await using var server = await StartAsync();
        var (mailbox, _) = await LinkAsync(server);

        (await PostAsync(server, MailboxProtocol.Access, Query(mailbox), credential)).StatusCode.ShouldBe(refused);
        (await PostAsync(server, MailboxProtocol.Linked, new { }, credential)).StatusCode.ShouldBe(refused);
    }

    // Nothing of a disabled person's or a suspended household's is deleted, so the mail server is told to leave it alone.
    [Theory]
    [InlineData("disabled")]
    [InlineData("suspended")]
    public async Task ForSomebodyNothingRunsFor_NothingIsLent_AndNothingIsForgotten(string why)
    {
        await using var server = await StartAsync();
        var (household, userId, ana) = await ElsewhereAsync(server);
        await ana.GetAsync(Local(_outlook.Approve(await StartedAsync(ana))));
        var mailbox = (await LinkedAsync(server)).ShouldHaveSingleItem();
        DateTimeOffset? now = server.Clock.GetUtcNow();
        await StopAsync(now);

        (await RefusalAsync(server, mailbox)).ShouldBe(MailboxRefusal.Stopped);
        (await LinkedAsync(server)).ShouldBe([mailbox with { Stopped = true }]);

        await StopAsync(null);
        (await LentAsync(server, mailbox)).Token.ShouldNotBeNull();

        Task StopAsync(DateTimeOffset? since) => server.ChangeAsync(async db =>
        {
            if (why == "disabled")
            {
                (await db.Users.FindAsync(userId))!.DisabledAt = since;
            }
            else
            {
                (await db.Tenants.FindAsync(household))!.SuspendedAt = since;
            }

            await db.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task NoToken_IsStoredInClear_OrShownOnThePage()
    {
        await using var server = await StartAsync();
        var (mailbox, ana) = await LinkAsync(server);
        server.Clock.Advance(TimeSpan.FromHours(2));
        await LentAsync(server, mailbox);

        var stored = string.Concat((await server.StoredFilesAsync()).Select(f => Encoding.Latin1.GetString(f.Bytes)));
        var page = await ana.PageAsync(Account);

        stored.ShouldContain("ana@outlook.example");
        _outlook.Issued.Count.ShouldBe(4);
        _outlook.Issued.ShouldAllBe(token => !stored.Contains(token) && !page.Contains(token));
    }

    // Whoever could write the store could otherwise read another's mail by copying their sign-in onto a row of their own.
    [Fact]
    public async Task ASealedSignIn_CopiedOntoAnotherPersonsRow_DoesNotOpen()
    {
        await using var server = await StartAsync();
        var (anas, _) = await LinkAsync(server);
        var bruno = server.SignedIn(await server.MintSessionAsync(await server.SeedPersonAsync(anas.HouseholdId, "Bruno")));
        await bruno.GetAsync(Local(_outlook.Approve(await StartedAsync(bruno), "bruno@outlook.example")));
        var brunos = (await LinkedAsync(server)).Single(m => m.Id != anas.Id);

        await server.ChangeAsync(async db =>
        {
            (await db.Mailboxes.FindAsync(brunos.Id))!.SignIn = (await db.Mailboxes.FindAsync(anas.Id))!.SignIn;
            await db.SaveChangesAsync();
        });

        (await AskAsync(server, brunos)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await LentAsync(server, anas)).Token!.AccessToken.ShouldBe("outlook-access-1");
    }

    // The mailboxes' sign-ins are under the households' data keys, so a new master key carries them along, and says
    // so of each before the previous one is thrown away.
    [Fact]
    public async Task ANewMasterKey_OpensTheMailboxesToo()
    {
        await using var server = await StartAsync();
        var (mailbox, _) = await LinkAsync(server);
        var next = Convert.ToBase64String(SealingKey.Generate().Export());
        var settings = server.Settings with { HouseholdConfig = new HouseholdConfigSettings { MasterKey = next } };

        var (exit, output) = await server.RunAsync(settings, AccountsServer.MasterKey, "rewrap-household-keys");

        exit.ShouldBe(0, output);
        output.ShouldContain("every one of the 1 sealed");
        await using var restarted = await AccountsServer.StartAsync(
            s => Configured(s, _outlook.Settings) with { HouseholdConfig = settings.HouseholdConfig }, server.Directory);
        (await LentAsync(restarted, mailbox)).Token!.AccessToken.ShouldBe("outlook-access-1");
    }

    private Task<AccountsServer> StartAsync(OutlookSettings? outlook = null) =>
        AccountsServer.StartAsync(s => Configured(s, outlook ?? _outlook.Settings));

    private static AccountsSettings Configured(AccountsSettings settings, OutlookSettings outlook) => settings with
    {
        Outlook = outlook,
        Callers = new Dictionary<string, string>
        {
            ["mcp-mail"] = MailCredential, ["agent"] = "agent-credential", ["mcp-sugary"] = "sugary-credential"
        }
    };

    private static async Task<(string Household, string UserId, AccountsServer.PageClient Person)> MemberAsync(AccountsServer server)
    {
        var household = (await server.MintOperatorAsync("Fran")).TenantId;
        var userId = await server.SeedPersonAsync(household, "Ana");
        return (household, userId, server.SignedIn(await server.MintSessionAsync(userId)));
    }

    // The home is never suspended, so this person is of another household.
    private static async Task<(string Household, string UserId, AccountsServer.PageClient Person)> ElsewhereAsync(AccountsServer server)
    {
        var (household, userId) = await server.SeedHouseholdAsync("Elsewhere", "Eva");
        return (household, userId, server.SignedIn(await server.MintSessionAsync(userId)));
    }

    private async Task<(LinkedMailbox Mailbox, AccountsServer.PageClient Person)> LinkAsync(AccountsServer server)
    {
        var (_, _, ana) = await MemberAsync(server);
        (await ana.GetAsync(Local(_outlook.Approve(await StartedAsync(ana))))).StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        return ((await LinkedAsync(server)).ShouldHaveSingleItem(), ana);
    }

    // Microsoft's page, as the link on the account page leads there.
    private static async Task<string> StartedAsync(AccountsServer.PageClient person, string query = "")
    {
        (await person.PageAsync(Account + query)).ShouldContain($"href=\"{Start}{WebUtility.HtmlEncode(query)}\"");
        var answer = await person.GetAsync(Start + query);
        answer.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return answer.Headers.Location!.AbsoluteUri;
    }

    private static async Task<string> RefusedAsync(AccountsServer.PageClient person, string address)
    {
        var answer = await person.GetAsync(Local(address));
        answer.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        return await answer.Content.ReadAsStringAsync();
    }

    private static string Local(string address) => new Uri(address).PathAndQuery;

    private static string Row(string page)
    {
        var row = MailboxesRow().Match(page);
        row.Success.ShouldBeTrue("the page has no Mailboxes line");
        return row.Value;
    }

    private static async Task<IReadOnlyList<LinkedMailbox>> LinkedAsync(AccountsServer server)
    {
        var answer = await PostAsync(server, MailboxProtocol.Linked, new { }, MailCredential);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await answer.Content.ReadFromJsonAsync<LinkedMailboxes>())!.Mailboxes;
    }

    private static async Task<MailboxAccess> LentAsync(AccountsServer server, LinkedMailbox mailbox, string? refused = null)
    {
        var answer = await AskAsync(server, mailbox, refused);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await answer.Content.ReadFromJsonAsync<MailboxAccess>())!;
    }

    private static async Task<MailboxRefusal> RefusalAsync(AccountsServer server, LinkedMailbox mailbox)
    {
        var answer = await AskAsync(server, mailbox);
        answer.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        return (await answer.Content.ReadFromJsonAsync<MailboxRefused>())!.Reason;
    }

    private static Task<HttpResponseMessage> AskAsync(AccountsServer server, LinkedMailbox mailbox, string? refused = null) =>
        PostAsync(server, MailboxProtocol.Access, Query(mailbox, refused), MailCredential);

    private static MailboxAccessQuery Query(LinkedMailbox mailbox, string? refused = null) =>
        new(mailbox.HouseholdId, mailbox.UserId, mailbox.Id, refused);

    private static Task<HttpResponseMessage> PostAsync(AccountsServer server, string path, object body, string credential)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, body.GetType()) };
        request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
        return server.Client().SendAsync(request);
    }

    [GeneratedRegex("""<details id="mailboxes".*?</details>""", RegexOptions.Singleline)]
    private static partial Regex MailboxesRow();
}