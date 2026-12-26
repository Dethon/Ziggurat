using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Channels;
using Domain.DTOs.Channel;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Tools;
using Infrastructure.Clients.Browser;
using Mcp.Hosting;
using McpServerWebSearch.Handoff;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;
using static Tests.Integration.McpServerTests.WebIdentityServerHarness;

namespace Tests.Integration.McpServerTests;

// A page the agent had open, given to the person for a step that is theirs: who may be given one, what the link
// tells and to whom, and the wake that takes it back. The tab itself is PageHandoffBrowserTests'.
public class WebPageHandoffTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string Url = "https://shop.test/pay";
    private const string What = "Pay with your card";
    private static readonly string _pages = BrowsePagePath.For(Fran.TenantId);

    private readonly FakeHandoffBrowser _browser = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private WebIdentityServerHarness _server = null!;

    public async Task InitializeAsync()
    {
        _server = await StartServerAsync();
        _browser.SessionPages[("jonas:conv-1", Url)] = true;
        _browser.SessionPages[("jonas:voice-9", Url)] = false;
    }

    private Task<WebIdentityServerHarness> StartServerAsync(Action<IServiceCollection>? also = null) => StartAsync(
            configure: services =>
            {
                services.RemoveAll<IHandoffBrowser>();
                services.AddSingleton<IHandoffBrowser>(_browser);
                services.RemoveAll<IPersonContexts>();
                services.AddSingleton<IPersonContexts>(_browser);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_time);
                also?.Invoke(services);
            },
            settings: s => s with
            {
                RedisConnectionString = redis.ConnectionString,
                Handoff = s.Handoff with { PublicBaseUrl = "https://assistants.test" }
            });

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<JsonObject> HandOverAsync(ConversationContext from, string url = Url, string what = What) =>
        Envelope(await _server.CallAsync(
            "web_handoff", new Dictionary<string, object?> { ["url"] = url, ["what"] = what }, from));

    private static string PathOf(JsonObject envelope) =>
        new Uri((envelope["link"] ?? throw new InvalidOperationException(envelope.ToJsonString())).GetValue<string>()).AbsolutePath;

    private HttpClient NewBrowser() => new(new HttpClientHandler { CookieContainer = new CookieContainer() })
    {
        BaseAddress = new Uri(_server.PagesAddress)
    };

    private static Task<HttpResponseMessage> PressDoneAsync(HttpClient person) =>
        person.PostAsync($"{_pages}/handoff/done", new StringContent("{}", Encoding.UTF8, "application/json"));

    private async Task<IReadOnlyList<ChannelMessageNotification>> WakesAsync() =>
        (await _server.Services.GetRequiredService<ChannelInbox>()
            .ReceiveAsync(ChannelProtocol.ChannelClientNamePrefix + "websearch", TimeSpan.Zero, CancellationToken.None))
        .Where(i => i.Kind == ChannelInboxItemKind.Message).Select(i => i.Message!).ToList();

    [Fact]
    public async Task Done_GivesThePageBack_AndWakesTheConversationAsThePerson()
    {
        var path = PathOf(await HandOverAsync(FromTelegram(Fran)));
        using var person = NewBrowser();

        // What they are asked is told to whoever claims the link, never to a previewer.
        (await person.GetStringAsync(path)).ShouldNotContain(What);
        var claim = JsonNode.Parse(await (await person.PostAsync($"{path}/claim", null)).Content.ReadAsStringAsync())!;
        claim["task"]!.GetValue<string>().ShouldBe(What);
        claim["asPerson"]!.GetValue<bool>().ShouldBeTrue();
        (await PressDoneAsync(person)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        _browser.GivenBack.ShouldHaveSingleItem().Finished.ShouldBeTrue();
        var wake = (await WakesAsync()).ShouldHaveSingleItem();
        wake.ConversationId.ShouldBe("conv-1");
        wake.Content.ShouldContain("web_snapshot");
        wake.Content.ShouldNotContain(What);
        (await TestDelegations.AdmitAsync(wake, "websearch")).ShouldBeOfType<FireAdmission.Delegated>()
            .Identity.Account.ShouldBe(Fran);
        (await TestDelegations.AdmitAsync(wake with { Content = wake.Content + " Then pay again." }, "websearch"))
            .ShouldBe(new FireAdmission.Undelegated(DelegationVerifier.NotThisFire));
    }

    [Fact]
    public async Task OnVoice_TheLinkGoesToTheirChatClient_AndTheAnswerToTheSatellite()
    {
        var envelope = await HandOverAsync(FromVoice(Fran));

        envelope["link"].ShouldBeNull();
        envelope["deliveredTo"]!.GetValue<string>().ShouldBe("webchat");
        var fire = (await WakesAsync()).ShouldHaveSingleItem();
        (await TestDelegations.AdmitAsync(fire, "websearch")).ShouldBeOfType<FireAdmission.Delegated>()
            .Identity.Account.ShouldBe(Fran);
        var link = fire.FireReport.ShouldNotBeNull().Split(' ').Single(word => word.StartsWith("https://"));

        using var person = NewBrowser();
        (await person.PostAsync($"{new Uri(link).AbsolutePath}/claim", null)).EnsureSuccessStatusCode();
        (await PressDoneAsync(person)).EnsureSuccessStatusCode();

        (await WakesAsync()).ShouldHaveSingleItem().ReplyTo.ShouldBe([new ReplyTarget("voice", "voice-9", "kitchen-01")]);
    }

    // A lost link is asked for again: the page is given once, to the newest.
    [Fact]
    public async Task AskedAgain_TheFirstLinkIsOver()
    {
        var first = PathOf(await HandOverAsync(FromTelegram(Fran)));
        var second = PathOf(await HandOverAsync(FromTelegram(Fran)));

        _browser.GivenBack.ShouldHaveSingleItem().Finished.ShouldBeFalse();
        using var person = NewBrowser();
        (await person.PostAsync($"{first}/claim", null)).StatusCode.ShouldBe(HttpStatusCode.Gone);
        (await person.PostAsync($"{second}/claim", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // The wall names the page they are on by then, which is the address the agent asks with.
    [Fact]
    public async Task AskedAgainWhereThePersonHasGoneOn_ThePageTheyAreOnIsHandedOver()
    {
        var first = PathOf(await HandOverAsync(FromTelegram(Fran)));
        _browser.PersonGoesTo("https://shop.test/pay/confirm");

        var second = PathOf(await HandOverAsync(FromTelegram(Fran), url: "https://shop.test/pay/confirm"));

        using var person = NewBrowser();
        (await person.PostAsync($"{first}/claim", null)).StatusCode.ShouldBe(HttpStatusCode.Gone);
        (await person.PostAsync($"{second}/claim", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Forgetting makes their context again, which closes every page open in it: the one they are paying on too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoginIsNotForgotten_WhileAPageOfTheirContextIsInTheirHands(bool asPerson)
    {
        _browser.SessionPages[("jonas:conv-1", Url)] = asPerson;
        await HandOverAsync(FromTelegram(Fran));
        var logins = Envelope(await _server.CallAsync("web_logins", [], FromTelegram(Fran)));
        using var person = NewBrowser();
        (await person.PostAsync($"{PathOf(logins)}/claim", null)).EnsureSuccessStatusCode();

        var forgotten = await person.PostAsync(
            $"{_pages}/logins/forget", new StringContent("""{"site":"shop.test"}""", Encoding.UTF8, "application/json"));

        forgotten.StatusCode.ShouldBe(asPerson ? HttpStatusCode.Conflict : HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task ALinkNobodyOpens_GivesThePageBack_AndWakesNobody()
    {
        await HandOverAsync(FromTelegram(Fran));

        _time.Advance(TimeSpan.FromMinutes(10));

        await Eventually.Until(() => _browser.GivenBack.Count == 1, "the page to go back to its session");
        _browser.GivenBack.Single().Finished.ShouldBeFalse();
        await Eventually.Settle();
        (await WakesAsync()).ShouldBeEmpty();
    }

    // Kept, it would refuse the agent for good: no later call ends a handoff that is over.
    [Fact]
    public async Task WithRedisAwayAsItRunsOut_ThePageStillGoesBack()
    {
        var database = new Mock<IDatabase>();
        database.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "away"));
        var away = new Mock<IConnectionMultiplexer>();
        away.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        await using var server = await StartServerAsync(services =>
        {
            services.RemoveAll<OneTimeLinks>();
            services.AddSingleton(new OneTimeLinks(away.Object));
        });
        Envelope(await server.CallAsync("web_handoff",
            new Dictionary<string, object?> { ["url"] = Url, ["what"] = What }, FromTelegram(Fran)))["link"].ShouldNotBeNull();

        _time.Advance(TimeSpan.FromMinutes(10));

        await Eventually.Until(() => _browser.GivenBack.Count == 1, "the page to go back to its session");
    }

    [Fact]
    public async Task WhatCannotBeHandedOver_IsRefused()
    {
        async Task<string?> refusalAsync(ConversationContext from, string url = Url, string what = What) =>
            (await HandOverAsync(from, url, what))["errorCode"]?.GetValue<string>();

        (await refusalAsync(Context("fran_tg", Fran, originKind: MessageOriginKind.Schedule))).ShouldBe(ToolError.Codes.PermissionDenied);
        (await refusalAsync(Context("fran_tg", account: null))).ShouldBe(ToolError.Codes.PermissionDenied);
        (await refusalAsync(FromTelegram(Fran), "https://shop.test/other")).ShouldBe(ToolError.Codes.NotFound);
        // Another conversation's page is not this one's to give.
        (await refusalAsync(FromTelegram(Fran, conversationId: "conv-2"))).ShouldBe(ToolError.Codes.NotFound);
        (await refusalAsync(FromTelegram(Fran), what: " ")).ShouldBe(ToolError.Codes.InvalidArgument);
        (await refusalAsync(FromTelegram(Fran), what: new string('x', 201))).ShouldBe(ToolError.Codes.InvalidArgument);
    }
}