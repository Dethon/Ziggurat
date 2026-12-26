using System.Net;
using System.Net.Sockets;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.Exceptions;
using Infrastructure.Clients.Accounts;
using Shouldly;
using Tests.Integration.Fixtures;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Tests.Integration.Accounts;

// Whether the accounts service answered, refused or could not be asked is judged in its clients and nowhere
// else, so each of their questions is asked here in every way a call can fail: whatever the way, it is one
// exception a reader can name, and a caller hanging up is never one of them.
public sealed class AccountsAwayTests : IDisposable
{
    private const string Household = "casa";
    private const string Credential = "credential";

    private static readonly HouseholdProof _proof = HouseholdProof.OfAssertion("an assertion");

    private static readonly Dictionary<string, Func<HttpClient, CancellationToken, Task>> _questions = new()
    {
        ["the agent's view"] = (http, ct) => Configuration(http).ForAgentAsync(Household, ct),
        ["a section"] = (http, ct) => Configuration(http).SettingsAsync(Household, _proof, ct),
        ["a section with nothing set"] = (http, ct) => Configuration(http).IdealistaKeysAsync(Household, _proof, ct),
        ["the Telegram bots"] = (http, ct) => Configuration(http).TelegramBotsAsync(ct),
        ["whom Sugary is off for"] = (http, ct) => Configuration(http).SugaryOffAsync(ct),
        ["the Lemonade boxes"] = (http, ct) => Configuration(http).LemonadeBoxesAsync(ct),
        ["the households' people"] = (http, ct) => Configuration(http).PeopleAsync(ct),
        ["the ChatGPT plan's token"] = (http, ct) => Configuration(http).ChatGptPlanTokenAsync(Household, null, ct),
        ["whose an identity is"] = (http, ct) => Accounts(http).ResolveAsync(ChannelIds.Telegram, "1", ct),
        ["the guest"] = (http, ct) => Accounts(http).GuestAsync(ChannelIds.Voice, ct),
        ["a session"] = (http, ct) => Accounts(http).SessionAsync("ana", "phone", ct),
        ["an app sign-in"] = (http, ct) => Accounts(http).RedeemAsync("code", "https://app.example", ct),
        ["a renewal"] = (http, ct) => Accounts(http).RenewAsync("ana", "phone", ct),
        ["a start code"] = (http, ct) => Accounts(http).RedeemStartAsync(1, "code", ct),
        ["a web link"] = (http, ct) => Accounts(http).MintWebLinkAsync(1, ct),
        ["a group's code"] = (http, ct) => Accounts(http).BindGroupAsync(-1, "code", ct),
        ["a group's household"] = (http, ct) => Accounts(http).GroupTenantAsync(-1, ct),
        ["a person's Telegram"] = (http, ct) => Accounts(http).TelegramIdOfAsync(new Account(Household, "ana"), ct),
        ["a tunnel's credential"] = (http, ct) => Tunnels(http).VerifyAsync("presented", "homeassistant", ct),
        ["who holds a server"] = (http, ct) => Tunnels(http).HoldersAsync("homeassistant", ct)
    };

    private readonly WireMockServer _accounts = WireMockServer.Start();

    public static TheoryData<string> Questions => [.. _questions.Keys];

    private static HouseholdConfigurationClient Configuration(HttpClient http) =>
        new(http, Credential, () => "the agent's token", redis: null, TimeProvider.System, TimeSpan.FromMinutes(1));

    private static AccountsResolverClient Accounts(HttpClient http) => new(http, Credential);

    private static TunnelCredentialClient Tunnels(HttpClient http) => new(http, Credential);

    public void Dispose() => _accounts.Dispose();

    // Each status it cannot answer under, the credential it does not know included: that is the deployment's to
    // mend, and says nothing about the household.
    [Theory]
    [MemberData(nameof(Questions))]
    public async Task AFailingStatus_IsTheServiceNotBeingThere(string question)
    {
        foreach (var status in (HttpStatusCode[])
                 [
                     HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway,
                     HttpStatusCode.ServiceUnavailable
                 ])
        {
            await AwayAsync(question, Answering((int)status, "Try later."));
        }
    }

    // What a proxy in between, or a service of another version, might send under a 200.
    [Theory]
    [MemberData(nameof(Questions))]
    public async Task AnAnswerThatDoesNotRead_IsTheServiceNotBeingThere(string question)
    {
        foreach (var body in (string[])["<html>Bad gateway</html>", "", "null", "42", """{ "householdId": """])
        {
            await AwayAsync(question, Answering(200, body));
        }
    }

    [Theory]
    [MemberData(nameof(Questions))]
    public async Task AServiceNobodyReaches_IsTheServiceNotBeingThere(string question)
    {
        await AwayAsync(question, new HttpClient { BaseAddress = new Uri(DeadEnd.Url()) });
        await AwayAsync(question, new HttpClient(new FailsBare()) { BaseAddress = new Uri(DeadEnd.Url()) });
    }

    // The client's own timeout is a cancellation too, and nobody asked for it.
    [Theory]
    [MemberData(nameof(Questions))]
    public async Task AServiceThatNeverAnswers_IsTheServiceNotBeingThere_OnceTheWaitIsUp(string question) =>
        await AwayAsync(question, AccountsAway.Silent());

    [Theory]
    [MemberData(nameof(Questions))]
    public async Task ACallerHangingUp_IsNotAnOutage(string question)
    {
        using var hangingUp = new CancellationTokenSource();
        var service = new NeverAnswers();
        using var http = new HttpClient(service) { BaseAddress = new Uri(DeadEnd.Url()) };
        var asked = _questions[question](http, hangingUp.Token);
        await service.Asked;

        await hangingUp.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => asked);
    }

    // However the call broke: what fails as the caller leaves may be the connection, and nobody is there to be told.
    [Theory]
    [MemberData(nameof(Questions))]
    public async Task ACallerHangingUp_AsTheConnectionBreaks_IsNotAnOutage(string question)
    {
        using var hangingUp = new CancellationTokenSource();
        using var http = new HttpClient(new BreaksAsItsCallerLeaves(hangingUp)) { BaseAddress = new Uri(DeadEnd.Url()) };

        await Should.ThrowAsync<OperationCanceledException>(() => _questions[question](http, hangingUp.Token));
    }

    [Theory]
    [InlineData(404, """{ "reason": "Unproven", "detail": "the assertion is Expired" }""", HouseholdConfigRefusal.Unproven)]
    [InlineData(400, """{ "reason": "BadQuery", "detail": "exactly one" }""", HouseholdConfigRefusal.BadQuery)]
    [InlineData(404, "<html>Not found</html>", HouseholdConfigRefusal.BadQuery)]
    public async Task ARefusal_IsNoOutage_AndSaysWhy(int status, string body, HouseholdConfigRefusal reason)
    {
        var refused = await Should.ThrowAsync<HouseholdConfigRefusedException>(
            () => _questions["a section"](Answering(status, body), CancellationToken.None));

        refused.Refusal.Reason.ShouldBe(reason);
    }

    // A tunnel's refusal is a 404 with its reason; one without is no word of the service's about the credential.
    [Fact]
    public async Task ATunnelRefusedWithNoReason_IsTheServiceNotBeingThere() =>
        await AwayAsync("a tunnel's credential", Answering(404, "<html>Not found</html>"));

    private static async Task AwayAsync(string question, HttpClient http)
    {
        using (http)
        {
            var away = await Should.ThrowAsync<AccountsUnavailableException>(() => _questions[question](http, CancellationToken.None));
            away.InnerException.ShouldNotBeNull();
        }
    }

    private HttpClient Answering(int status, string body)
    {
        _accounts.Reset();
        _accounts.Given(Request.Create()).RespondWith(Response.Create().WithStatusCode(status).WithBody(body));
        return new HttpClient { BaseAddress = new Uri(_accounts.Url + "/") };
    }

    private sealed class BreaksAsItsCallerLeaves(CancellationTokenSource caller) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await caller.CancelAsync();
            throw new SocketException((int)SocketError.ConnectionReset);
        }
    }
}