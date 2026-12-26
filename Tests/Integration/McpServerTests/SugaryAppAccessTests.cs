using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using McpServerSugary.Channel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// The app's API believes the person the proxy's session check named in the assertion it signs and
// the proxy copies onto every request, and nothing else: not the three plain headers beside it, no
// code to type and no cookie of its own. A request without a believable assertion did not come
// through the check and is answered 401, which is what sends the app to sign in. /mcp keeps the
// deployment secret, and the headers do not open it.
public class SugaryAppAccessTests
{
    // One check stands in front of every /api path, so a route of each method stands for the rest.
    public static TheoryData<string, string> ApiRoutes => new()
    {
        { "GET", "/api/session" },
        { "POST", "/api/meals" },
        { "PUT", $"/api/doses/{Guid.NewGuid()}" },
        { "DELETE", "/api/day-notes/2026-10-12" },
        { "GET", "/api/export/meals.csv" },
        { "POST", "/api/estimates" },
        { "GET", "/api/nope" }
    };

    [Theory]
    [MemberData(nameof(ApiRoutes))]
    public async Task ARequestWithoutTheProxysHeaders_IsRefusedByEveryApiRoute(string method, string path)
    {
        await using var server = await SugaryServer.StartAsync();

        var response = await server.Browser().SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method is "POST" or "PUT" ? JsonContent.Create(new { }) : null
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // The three plain headers are what any container on the compose network could write: without
    // the accounts service's signature over them, a request is nobody.
    [Fact]
    public async Task ARequestWithThePlainHeadersButNoAssertion_IsRefused()
    {
        await using var server = await SugaryServer.StartAsync();
        var browser = server.Forwarded(SugaryServer.Her, assertion: null);

        (await browser.GetAsync("/api/meals")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // Signed by a key the accounts service does not publish, signed for another app's route, the
    // household's guest, or out of date: none of them is a person signed in to Sugary.
    public static TheoryData<string, string> UnbelievedAssertions => new()
    {
        { "forged", TestAssertions.Forged(SugaryServer.Her, SugaryChannel.ChannelId) },
        { "for the chat hub", TestAssertions.Of(SugaryServer.Her, ChannelIds.SignalR) },
        { "the guest", TestAssertions.OfGuest(SugaryServer.Her.TenantId, SugaryChannel.ChannelId) },
        {
            "expired", TestAssertions.Of(SugaryServer.Her, SugaryChannel.ChannelId,
                now: DateTimeOffset.UtcNow.AddHours(-1), lifetime: TimeSpan.FromMinutes(10))
        }
    };

    [Theory]
    [MemberData(nameof(UnbelievedAssertions))]
    public async Task ARequestWhoseAssertionIsNotBelieved_IsRefused(string _, string assertion)
    {
        await using var server = await SugaryServer.StartAsync();
        var browser = server.Forwarded(SugaryServer.Her, assertion);

        (await browser.GetAsync("/api/meals")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // Nobody can say who uses Sugary while the accounts service takes too long to: asked for again in a moment,
    // which is not an error of Sugary's own nor Sugary being off for them.
    [Fact]
    public async Task WhileTheHouseholdsPeopleCannotBeRead_ARequestIsToTryAgain()
    {
        await using var households = AccountsAway.SilentHouseholds();
        await using var server = await SugaryServer.StartAsync(
            services: s => s.Replace(ServiceDescriptor.Singleton<IHouseholdConfiguration>(households)));

        await ShouldBeUnreadableAsync(await server.As(SugaryServer.Her).GetAsync("/api/meals"));
    }

    // A route that reads the day needs the household's zone, which is asked for on its own and may go unanswered
    // where who uses Sugary was still known.
    [Fact]
    public async Task WhileTheHouseholdsZoneCannotBeRead_ARouteOnItsDayIsToTryAgain()
    {
        var households = new Mock<IHouseholdConfiguration>();
        households.Setup(h => h.SugaryPeopleAsync(It.IsAny<string>(), It.IsAny<HouseholdProof>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HouseholdSugaryPeople([]));
        households.Setup(h => h.SettingsAsync(It.IsAny<string>(), It.IsAny<HouseholdProof>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(AccountsAway.Failure());
        await using var server = await SugaryServer.StartAsync(
            services: s => s.Replace(ServiceDescriptor.Singleton(households.Object)));

        await ShouldBeUnreadableAsync(await server.As(SugaryServer.Her).GetAsync("/api/glucose/cycle"));
    }

    private static async Task ShouldBeUnreadableAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, body);
        JsonNode.Parse(body)!["code"]!.GetValue<string>().ShouldBe("accounts-unavailable");
    }

    // Who the request is from is what was signed; plain headers naming someone else change nothing.
    [Fact]
    public async Task AnAssertionNamingHer_UnderHeadersNamingHim_ActsForHer()
    {
        await using var server = await SugaryServer.StartAsync();
        var her = server.As(SugaryServer.Her);
        (await her.PostAsJsonAsync("/api/meals", Meal("her paella"))).StatusCode.ShouldBe(HttpStatusCode.Created);

        var spoofed = server.Forwarded(
            SugaryServer.Him, TestAssertions.Of(SugaryServer.Her, SugaryChannel.ChannelId));

        (await spoofed.GetFromJsonAsync<JsonArray>("/api/meals"))!.Single()!["notes"]!.GetValue<string>()
            .ShouldBe("her paella");
        (await server.As(SugaryServer.Him).GetFromJsonAsync<JsonArray>("/api/meals"))!.ShouldBeEmpty();
    }

    // Signing in and out is the accounts service's, for every app at once; the app has neither.
    [Theory]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task TheAppsOwnSignInAndSignOut_AreGone(string method)
    {
        await using var server = await SugaryServer.StartAsync();
        var her = server.As(SugaryServer.Her);

        var response = await her.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/session")
        {
            Content = method == "POST" ? JsonContent.Create(new { code = "tortilla" }) : null
        });

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task TheHeaders_DoNotOpenMcp()
    {
        await using var server = await SugaryServer.StartAsync();
        var her = server.As(SugaryServer.Her);

        var response = await her.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static JsonObject Meal(string notes) => new()
    {
        ["eatenAt"] = "2026-10-11T13:30:00+02:00",
        ["notes"] = notes,
        ["outcome"] = "unknown",
        ["items"] = new JsonArray(new JsonObject
        {
            ["name"] = "rice",
            ["grams"] = 150,
            ["carbsPer100g"] = 28,
            ["carbsLow"] = 32,
            ["carbs"] = 42,
            ["carbsHigh"] = 52,
            ["source"] = "estimate"
        })
    };

    [Fact]
    public async Task AnUnknownApiRoute_IsNotAnsweredWithTheApp()
    {
        await using var server = await SugaryServer.StartAsync();
        var her = server.As(SugaryServer.Her);

        (await her.GetAsync("/api/nope")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}