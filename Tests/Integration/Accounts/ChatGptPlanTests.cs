using System.Net;
using System.Net.Http.Json;
using System.Text;
using Accounts.ChatGpt;
using Accounts.Configuration;
using Accounts.Settings;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Domain.Exceptions;
using Domain.Security;
using Infrastructure.Clients.Accounts;
using Microsoft.AspNetCore.WebUtilities;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

// The home's ChatGPT plan: an owner signs in on OpenAI's page and pastes back the address it sent them
// to, the sign-in is kept sealed and kept signed in here, and the agent is lent one access token at a
// time. OpenAI is a fake answering as its documentation says.
public class ChatGptPlanTests : IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";

    private FakeChatGpt _openAi = null!;

    public async Task InitializeAsync() => _openAi = await FakeChatGpt.StartAsync();

    public async Task DisposeAsync() => await _openAi.DisposeAsync();

    [Fact]
    public async Task AnOwnerWhoContinuesWithChatGpt_ConnectsThePlan_AndTheHouseholdsReadersAreToldItsModels()
    {
        await using var server = await StartAsync();
        var (home, admin) = await HomeAsync(server);

        var page = await StartedAsync(admin);
        var asked = QueryHelpers.ParseQuery(new Uri(page).Query);
        var saved = await FinishAsync(admin, _openAi.Approve(page));

        asked["client_id"].ToString().ShouldBe("dynamic_agent_client");
        asked["agent_name_hint"].ToString().ShouldBe("Ziggurat");
        asked["ext_agent_host_id"].ToString().ShouldStartWith("urn:uuid:");
        asked["code_challenge_method"].ToString().ShouldBe("S256");
        asked["scope"].ToString().ShouldContain("chatgpt.tokens.use.direct");
        var status = saved.ChatGptPlan.ShouldNotBeNull();
        status.State.ShouldBe(ChatGptPlanState.Connected);
        status.Email.ShouldBe("ana@example.com");
        status.ConnectedAt.ShouldBe(server.Clock.GetUtcNow());
        status.Models.ShouldBe(["gpt-6-luna", "gpt-6-sol"]);

        var plan = (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan.ShouldNotBeNull();
        plan.Models.ShouldBe([new("gpt-6-luna", 400_000, ["low", "high"]), new("gpt-6-sol", 400_000, ["low", "high"])]);
        plan.Connection.ShouldNotBeNullOrEmpty();
        (await ChangesAsync(admin)).ShouldBe(["Connected a ChatGPT plan"]);
    }

    // The refresh token is a month of the owner's plan: sealed at rest, and in no answer.
    [Fact]
    public async Task NoToken_IsStoredInClear_OrAnsweredToAnOwner()
    {
        await using var server = await StartAsync();
        var (_, admin) = await HomeAsync(server);
        var page = await StartedAsync(admin);

        var answer = await admin.PostAsync(AdminProtocol.ChatGptPlanFinish, new ChatGptSignInFinish(_openAi.Approve(page)));

        var said = await answer.Content.ReadAsStringAsync();
        said.ShouldNotContain(_openAi.AccessToken);
        said.ShouldNotContain(_openAi.RefreshToken);
        var stored = string.Concat((await server.StoredFilesAsync()).Select(f => Encoding.Latin1.GetString(f.Bytes)));
        stored.ShouldContain("chatGptPlan");
        stored.ShouldNotContain(_openAi.AccessToken);
        stored.ShouldNotContain(_openAi.RefreshToken);
    }

    [Fact]
    public async Task AnAddressThatIsNotThisSignIns_ConnectsNothing()
    {
        await using var server = await StartAsync();
        var (home, admin) = await HomeAsync(server);
        var page = await StartedAsync(admin);
        var address = _openAi.Approve(page);

        (await RefusedAsync(admin, "gpt")).ShouldContain("http://127.0.0.1:41455/auth/callback");
        (await RefusedAsync(admin, address.Replace("state=", "state=x"))).ShouldContain("another sign-in");
        (await RefusedAsync(admin, "http://127.0.0.1:41455/auth/callback?error=access_denied&state="
                                   + QueryHelpers.ParseQuery(new Uri(page).Query)["state"])).ShouldContain("declined");
        // Declining ended the attempt, so its address is spent.
        (await RefusedAsync(admin, address)).ShouldContain("another sign-in");

        (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan.ShouldBeNull();
    }

    [Fact]
    public async Task ASignInLeftTooLong_HasExpired()
    {
        await using var server = await StartAsync();
        var (_, admin) = await HomeAsync(server);
        var address = _openAi.Approve(await StartedAsync(admin));
        server.Clock.Advance(TimeSpan.FromMinutes(16));

        (await RefusedAsync(admin, address)).ShouldContain("expired");
    }

    // What was issued and not kept is a session nobody could end, so it is ended there and then.
    [Theory]
    [InlineData("scope", "did not allow")]
    [InlineData("nonce", "does not say who")]
    [InlineData("issuer", "does not say who")]
    [InlineData("expired", "does not say who")]
    [InlineData("models", "no models")]
    public async Task ASignInThatDoesNotHold_ConnectsNothing_AndIsRevoked(string wrong, string said)
    {
        await using var server = await StartAsync();
        var (home, admin) = await HomeAsync(server);
        switch (wrong)
        {
            case "scope":
                _openAi.Scope = "openid email";
                break;
            case "issuer":
                _openAi.Issuer = "https://elsewhere.example";
                break;
            case "expired":
                _openAi.IdTokenExpires = AccountsServer.StartedAt.AddHours(-1);
                break;
            case "models":
                _openAi.Models = [];
                break;
        }

        var refused = await RefusedAsync(admin, _openAi.Approve(await StartedAsync(admin), nonce: wrong == "nonce" ? "other" : null));

        refused.ShouldContain(said);
        _openAi.Revoked.ShouldBe([_openAi.RefreshToken]);
        (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan.ShouldBeNull();
    }

    // An issued client id is one account's: signing in again is as that client, and another account is
    // registered as another.
    [Fact]
    public async Task SigningInAgain_IsAsTheSameClient_AndAnotherAccountOnlyWhenAskedFor()
    {
        await using var server = await StartAsync();
        var (_, admin) = await HomeAsync(server);
        var first = await StartedAsync(admin);
        await FinishAsync(admin, _openAi.Approve(first));
        var before = _openAi.RefreshToken;

        var again = QueryHelpers.ParseQuery(new Uri(await StartedAsync(admin)).Query);
        again["client_id"].ToString().ShouldBe(FakeChatGpt.ClientId);
        again["login_hint"].ToString().ShouldBe("ana@example.com");
        again.ShouldNotContainKey("agent_name_hint");
        again["ext_agent_host_id"].ShouldBe(QueryHelpers.ParseQuery(new Uri(first).Query)["ext_agent_host_id"]);
        (await RefusedAsync(admin, _openAi.Approve(await StartedAsync(admin), subject: "user-2"))).ShouldContain("another ChatGPT account");

        var other = await StartedAsync(admin, another: true);
        QueryHelpers.ParseQuery(new Uri(other).Query)["client_id"].ToString().ShouldBe("dynamic_agent_client");
        var saved = await FinishAsync(admin, _openAi.Approve(other, subject: "user-2", email: "bruno@example.com"));

        saved.ChatGptPlan!.Email.ShouldBe("bruno@example.com");
        _openAi.Revoked.ShouldContain(before);
    }

    [Fact]
    public async Task TheAgent_IsLentAnAccessToken_RefreshedBeforeItExpires_WithNobodyTold()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var agent = AgentsReader(server);
        var first = (await agent.ChatGptPlanTokenAsync(home, null, CancellationToken.None)).ShouldNotBeNull();
        server.Clock.Advance(TimeSpan.FromMinutes(50));
        (await agent.ChatGptPlanTokenAsync(home, null, CancellationToken.None))!.AccessToken.ShouldBe(first.AccessToken);
        server.Clock.Advance(TimeSpan.FromMinutes(6));

        var second = (await agent.ChatGptPlanTokenAsync(home, null, CancellationToken.None)).ShouldNotBeNull();

        first.AccessToken.ShouldBe("access-1");
        second.ShouldBe(new ChatGptPlanToken(first.Connection, "access-2", 3600));
        _openAi.Refreshed.ShouldBe(["refresh-1"]);
        first.ToString().ShouldNotContain("access-1");
    }

    // OpenAI ends the session of whoever presents a spent refresh token, so a household's turns asking
    // together ask once.
    [Fact]
    public async Task ManyTurnsAskingAtOnce_RefreshOnce()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        server.Clock.Advance(TimeSpan.FromHours(2));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => AgentsReader(server).ChatGptPlanTokenAsync(home, null, CancellationToken.None)));

        tokens.Select(t => t!.AccessToken).Distinct().ShouldBe(["access-2"]);
        _openAi.Refreshed.ShouldBe(["refresh-1"]);
    }

    [Fact]
    public async Task ATokenOpenAiRefused_IsReplaced_AndOneAlreadyReplacedIsNotAgain()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var agent = AgentsReader(server);
        var refused = ChatGptPlanToken.FingerprintOf("access-1");

        (await agent.ChatGptPlanTokenAsync(home, refused, CancellationToken.None))!.AccessToken.ShouldBe("access-2");
        (await agent.ChatGptPlanTokenAsync(home, refused, CancellationToken.None))!.AccessToken.ShouldBe("access-2");

        _openAi.Refreshed.ShouldBe(["refresh-1"]);
    }

    [Fact]
    public async Task ASignInOpenAiEnded_IsShownSo_AndPaysForNothing()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var (_, admin) = await HomeAsync(server);
        _openAi.Refusing = (HttpStatusCode.BadRequest, """{"error":{"code":"refresh_token_invalidated"}}""");
        server.Clock.Advance(TimeSpan.FromHours(2));

        (await AgentsReader(server).ChatGptPlanTokenAsync(home, null, CancellationToken.None)).ShouldBeNull();

        var status = (await KeysAsync(admin)).ChatGptPlan!;
        status.State.ShouldBe(ChatGptPlanState.Ended);
        status.Email.ShouldBe("ana@example.com");
        status.Reason.ShouldBe(ChatGptPlans.SignInAgain);
        (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan.ShouldBeNull();
    }

    // Checked again by its owner, an ended sign-in is said to have ended, beside the check.
    [Fact]
    public async Task CheckingASignInOpenAiEnded_SaysSo()
    {
        await using var server = await StartAsync();
        await ConnectedAsync(server);
        var (_, admin) = await HomeAsync(server);
        _openAi.Refusing = (HttpStatusCode.BadRequest, """{"error":{"code":"refresh_token_invalidated"}}""");

        var answer = await admin.PostAsync(AdminProtocol.ChatGptPlanCheck, null);

        var found = (await answer.Content.ReadFromJsonAsync<AdminSaved<HouseholdKeys>>())!;
        found.Value.ChatGptPlan!.State.ShouldBe(ChatGptPlanState.Ended);
        found.Warning.ShouldBe(ChatGptPlans.SignInAgain);
    }

    // A network failure forgets nothing: the token that still has time is lent, and the next one asked
    // for once OpenAI answers is refreshed.
    [Fact]
    public async Task AnOutage_ForgetsNothing()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var agent = AgentsReader(server);
        _openAi.Refusing = (HttpStatusCode.ServiceUnavailable, "down");
        server.Clock.Advance(TimeSpan.FromMinutes(57));

        (await agent.ChatGptPlanTokenAsync(home, null, CancellationToken.None))!.AccessToken.ShouldBe("access-1");
        server.Clock.Advance(TimeSpan.FromMinutes(10));
        await Should.ThrowAsync<AccountsUnavailableException>(() => agent.ChatGptPlanTokenAsync(home, null, CancellationToken.None));
        _openAi.Refusing = null;

        (await agent.ChatGptPlanTokenAsync(home, null, CancellationToken.None))!.AccessToken.ShouldBe("access-2");
    }

    // OpenAI's list is the plan's, and changes with it: read again with every refresh.
    [Fact]
    public async Task TheModels_AreReadAgainWithARefresh_AndKeptWhereTheyCannotBe()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var (_, admin) = await HomeAsync(server);
        _openAi.Models = ["gpt-7"];

        var checkedNow = (await (await admin.PostAsync(AdminProtocol.ChatGptPlanCheck)).Content.ReadFromJsonAsync<AdminSaved<HouseholdKeys>>())!;
        _openAi.ModelsRefusing = HttpStatusCode.BadGateway;
        await admin.PostAsync(AdminProtocol.ChatGptPlanCheck);

        checkedNow.Value.ChatGptPlan!.Models.ShouldBe(["gpt-7"]);
        (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan!.Models.Select(m => m.Name).ShouldBe(["gpt-7"]);
        (await ChangesAsync(admin)).ShouldBe(["Checked the ChatGPT plan", "Checked the ChatGPT plan", "Connected a ChatGPT plan"], ignoreOrder: true);
    }

    [Fact]
    public async Task Disconnected_ThePlanIsEndedAtOpenAiToo_AndAnUnconfirmedEndIsSaid()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var (_, admin) = await HomeAsync(server);

        var ended = await DeleteAsync(admin);

        ended.Value.ChatGptPlan!.State.ShouldBe(ChatGptPlanState.NotConnected);
        ended.Value.ChatGptPlan.Email.ShouldBe("ana@example.com");
        _openAi.Revoked.ShouldBe(["refresh-1"]);
        (await AgentsReader(server).ChatGptPlanTokenAsync(home, null, CancellationToken.None)).ShouldBeNull();

        await FinishAsync(admin, _openAi.Approve(await StartedAsync(admin)));
        _openAi.Refusing = (HttpStatusCode.ServiceUnavailable, "down");
        var unconfirmed = await DeleteAsync(admin);

        unconfirmed.Value.ChatGptPlan!.State.ShouldBe(ChatGptPlanState.NotConnected);
        unconfirmed.Warning.ShouldNotBeNull().ShouldContain("OpenAI did not confirm it");
    }

    // The owner's choice reaches whoever pays with the plan, and outlives signing out and in again.
    [Fact]
    public async Task AnOwner_KeepsOpenRouterFromAnsweringForThePlan_UntilTheyAllowItAgain()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var (_, admin) = await HomeAsync(server);
        (await planAsync())!.AllowsOpenRouter.ShouldBeTrue();
        (await KeysAsync(admin)).ChatGptPlan!.AllowsOpenRouter.ShouldBeTrue();

        (await EditAsync(admin, new ChatGptPlanEdit(false))).ChatGptPlan!.AllowsOpenRouter.ShouldBeFalse();

        (await planAsync())!.AllowsOpenRouter.ShouldBeFalse();
        (await ChangesAsync(admin)).ShouldContain("Changed whether OpenRouter answers for the ChatGPT plan");
        server.Clock.Advance(TimeSpan.FromHours(2));
        await AgentsReader(server).ChatGptPlanTokenAsync(home, null, CancellationToken.None);
        (await planAsync())!.AllowsOpenRouter.ShouldBeFalse();

        await DeleteAsync(admin);
        (await planAsync()).ShouldBeNull();
        (await admin.PutAsync(AdminProtocol.ChatGptPlan, new ChatGptPlanEdit(true))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await FinishAsync(admin, _openAi.Approve(await StartedAsync(admin)));
        (await planAsync())!.AllowsOpenRouter.ShouldBeFalse();

        await EditAsync(admin, new ChatGptPlanEdit(true));
        (await planAsync())!.AllowsOpenRouter.ShouldBeTrue();
        (await admin.PutAsync(AdminProtocol.ChatGptPlan, new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        async Task<ChatGptPlan?> planAsync() => (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan;
    }

    // OpenAI ending the sign-in is no owner's word that OpenRouter may answer: the plan stands as it was, with
    // no token to be had, until an owner connects it again, disconnects it or allows OpenRouter.
    [Fact]
    public async Task ASignInOpenAiEnded_LeavesOpenRouterOut_WhereItsOwnerDid()
    {
        await using var server = await StartAsync();
        var home = await ConnectedAsync(server);
        var (_, admin) = await HomeAsync(server);
        await EditAsync(admin, new ChatGptPlanEdit(false));
        _openAi.Refusing = (HttpStatusCode.BadRequest, """{"error":{"code":"refresh_token_invalidated"}}""");
        server.Clock.Advance(TimeSpan.FromHours(2));

        (await AgentsReader(server).ChatGptPlanTokenAsync(home, null, CancellationToken.None)).ShouldBeNull();

        (await KeysAsync(admin)).ChatGptPlan!.State.ShouldBe(ChatGptPlanState.Ended);
        var plan = (await planAsync()).ShouldNotBeNull();
        plan.AllowsOpenRouter.ShouldBeFalse();
        plan.Models.Select(m => m.Name).ShouldBe(["gpt-6-luna", "gpt-6-sol"]);

        await EditAsync(admin, new ChatGptPlanEdit(true));
        (await planAsync()).ShouldBeNull();
        await EditAsync(admin, new ChatGptPlanEdit(false));
        (await planAsync()).ShouldNotBeNull();
        await DeleteAsync(admin);
        (await planAsync()).ShouldBeNull();

        async Task<ChatGptPlan?> planAsync() => (await AgentsReader(server).ForAgentAsync(home, CancellationToken.None)).ChatGptPlan;
    }

    [Fact]
    public async Task AnotherHousehold_ConnectsNone_AndIsShownNone()
    {
        await using var server = await StartAsync();
        var (household, ana) = await server.SeedHouseholdAsync("Casa", "Ana");
        var admin = server.Admin(await server.MintSessionAsync(ana));

        (await admin.PostAsync(AdminProtocol.ChatGptPlanStart, new ChatGptSignInStart())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsync(AdminProtocol.ChatGptPlanFinish, new ChatGptSignInFinish("x"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PutAsync(AdminProtocol.ChatGptPlan, new ChatGptPlanEdit(false))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await KeysAsync(admin)).ChatGptPlan.ShouldBeNull();
        (await AgentsReader(server).ChatGptPlanTokenAsync(household, null, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task WithNoMasterKey_NobodyIsSentToOpenAi()
    {
        await using var server = await StartAsync(settings => settings with { HouseholdConfig = new HouseholdConfigSettings() });
        var (_, admin) = await HomeAsync(server);

        (await admin.PostAsync(AdminProtocol.ChatGptPlanStart, new ChatGptSignInStart())).StatusCode
            .ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    // SexyTime's server holds the agent's credential, and no shared server's opens it at all.
    [Fact]
    public async Task OnlyTheAgent_IsLentTheToken()
    {
        await using var server = await StartAsync(settings => settings with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential, ["mcp-sugary"] = "sugary-credential" }
        });
        var home = await ConnectedAsync(server);

        await Should.ThrowAsync<AccountsUnavailableException>(() => Reader(server, "sugary-credential", withAgentToken: true)
            .ChatGptPlanTokenAsync(home, null, CancellationToken.None));
        await Should.ThrowAsync<HouseholdConfigRefusedException>(() => Reader(server, AgentCredential, withAgentToken: false)
            .ChatGptPlanTokenAsync(home, null, CancellationToken.None));
    }

    // What the pickers go by: the home on its plan and with no key of its own, another household on its key.
    [Fact]
    public async Task ThePickersReaders_AreToldWhatAHouseholdPaysWith()
    {
        await using var server = await StartAsync(settings => settings with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential, ["mcp-channel-signalr"] = "hub-credential" }
        });
        var home = await ConnectedAsync(server);
        var (casa, ana) = await server.SeedHouseholdAsync("Casa", "Ana");
        await server.Service<HouseholdConfigStore>().SaveAsync(casa, HouseholdSections.KeysSchema,
            HouseholdSections.KeysSchema.Write(new KeysSection { OpenRouter = new OpenRouterKey("sk-or-v1-something") }), CancellationToken.None);
        var fran = (await server.MintOperatorAsync("Fran")).UserId;

        var homes = await payingAsync(home, fran);
        var casas = await payingAsync(casa, ana);

        homes.ShouldBe(new HouseholdPaying(OwnKey: false, IsHome: true, homes!.Plan));
        homes.Plan!.Models.Select(m => m.Name).ShouldBe(["gpt-6-luna", "gpt-6-sol"]);
        casas.ShouldBe(new HouseholdPaying(OwnKey: true, IsHome: false, null));

        async Task<HouseholdPaying?> payingAsync(string household, string user)
        {
            var assertion = (await server.VerifyAsync(await server.MintSessionAsync(user), channel: "signalr"))
                .Headers.GetValues(ForwardedAccount.AssertionHeader).Single();
            return (await Reader(server, "hub-credential", withAgentToken: false)
                .AgentNamesAsync(household, HouseholdProof.OfAssertion(assertion), CancellationToken.None)).Paying;
        }
    }

    private Task<AccountsServer> StartAsync(Func<AccountsSettings, AccountsSettings>? configure = null) =>
        AccountsServer.StartAsync(settings =>
        {
            var pointed = settings with
            {
                ChatGptPlan = _openAi.Settings,
                Callers = new Dictionary<string, string> { ["agent"] = AgentCredential }
            };
            return configure?.Invoke(pointed) ?? pointed;
        });

    private static async Task<(string Home, AccountsServer.AdminClient Admin)> HomeAsync(AccountsServer server)
    {
        var fran = await server.MintOperatorAsync("Fran");
        return ((await server.Service<HouseholdConfigStore>().HomeAsync(CancellationToken.None))!.Id,
            server.Admin(await server.MintSessionAsync(fran.UserId)));
    }

    private async Task<string> ConnectedAsync(AccountsServer server)
    {
        var (home, admin) = await HomeAsync(server);
        await FinishAsync(admin, _openAi.Approve(await StartedAsync(admin)));
        return home;
    }

    private static async Task<string> StartedAsync(AccountsServer.AdminClient admin, bool another = false)
    {
        var answer = await admin.PostAsync(AdminProtocol.ChatGptPlanStart, new ChatGptSignInStart(another));
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<ChatGptSignInPage>())!.Url;
    }

    private static async Task<HouseholdKeys> FinishAsync(AccountsServer.AdminClient admin, string address)
    {
        var answer = await admin.PostAsync(AdminProtocol.ChatGptPlanFinish, new ChatGptSignInFinish(address));
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<AdminSaved<HouseholdKeys>>())!.Value;
    }

    private static async Task<string> RefusedAsync(AccountsServer.AdminClient admin, string address)
    {
        var answer = await admin.PostAsync(AdminProtocol.ChatGptPlanFinish, new ChatGptSignInFinish(address));
        answer.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<AdminRefusal>())!.Message;
    }

    private static async Task<AdminSaved<HouseholdKeys>> DeleteAsync(AccountsServer.AdminClient admin) =>
        (await (await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, AdminProtocol.ChatGptPlan)))
            .Content.ReadFromJsonAsync<AdminSaved<HouseholdKeys>>())!;

    private static async Task<HouseholdKeys> EditAsync(AccountsServer.AdminClient admin, ChatGptPlanEdit edit)
    {
        var answer = await admin.PutAsync(AdminProtocol.ChatGptPlan, edit);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<AdminSaved<HouseholdKeys>>())!.Value;
    }

    private static async Task<HouseholdKeys> KeysAsync(AccountsServer.AdminClient admin) =>
        (await (await admin.GetAsync(AdminProtocol.Keys)).Content.ReadFromJsonAsync<HouseholdKeys>())!;

    private static async Task<IReadOnlyList<string>> ChangesAsync(AccountsServer.AdminClient admin) =>
        [.. (await (await admin.GetAsync(AdminProtocol.HouseholdChanges)).Content.ReadFromJsonAsync<List<AdminChangeEntry>>())!.Select(c => c.Summary)];

    private static HouseholdConfigurationClient AgentsReader(AccountsServer server) => Reader(server, AgentCredential, withAgentToken: true);

    private static HouseholdConfigurationClient Reader(AccountsServer server, string credential, bool withAgentToken) =>
        new(server.Client(), credential,
            withAgentToken ? HouseholdConfigurationClient.AgentToken(McpTestSecret.CallTokens) : () => "not-a-token",
            redis: null, TimeProvider.System, TimeSpan.FromMinutes(1));
}