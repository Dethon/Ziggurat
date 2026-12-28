using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.Security;
using McpServerSugary.Channel;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sugary;

// What a phone shows of her log is read again when it may be old, or was never read. No model is asked.
[Collection(WebChatE2ECollections.Sugary)]
[Trait("Category", "E2E")]
public class SugaryReadAgainE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task WhatIsOldOrWasNeverRead_IsReadAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        await SideBySide.RunAsync(
            ALogLeftOpen_IsReadAgain_WhenThePhoneComesBackToIt,
            AnAppThatOpenedWithNoAnswer_AsksAgain_AndIsThenAsItWouldHaveOpened,
            ATabTheProfileTakesAwayOnceItIsRead_GivesWayToTheFirstOne,
            APeriodThatCouldNotBeRead_ShowsNoOtherPeriodsFigures);
    }

    // Left open overnight, the Log showed yesterday's: a meal deleted on the other phone, none of those noted there.
    private async Task ALogLeftOpen_IsReadAgain_WhenThePhoneComesBackToIt()
    {
        var tag = Guid.NewGuid().ToString("N")[..4];
        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        var deleted = await MealAsync(api, $"soup {tag}");
        await using var phone = await PhoneAsync(eva);
        var page = await phone.NewPageAsync();
        await page.GotoAsync($"{fixture.SugaryUrl}/#log");
        await Assertions.Expect(page.Locator(".meal-row", new PageLocatorOptions { HasText = $"soup {tag}" })).ToHaveCountAsync(1, Patient);
        (await api.DeleteAsync($"/api/meals/{deleted}")).EnsureSuccessStatusCode();
        await MealAsync(api, $"stew {tag}");

        await page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))");

        await Assertions.Expect(page.Locator(".meal-row", new PageLocatorOptions { HasText = $"stew {tag}" })).ToHaveCountAsync(1, Patient);
        await Assertions.Expect(page.Locator(".meal-row", new PageLocatorOptions { HasText = $"soup {tag}" })).ToHaveCountAsync(0, Patient);
    }

    // Without a signal for the second the app opened in, there were no estimates until it was opened again, what she had
    // begun of a meal was not there, and her profile read as never filled in.
    private async Task AnAppThatOpenedWithNoAnswer_AsksAgain_AndIsThenAsItWouldHaveOpened()
    {
        var tag = Guid.NewGuid().ToString("N")[..4];
        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        await using var phone = await PhoneAsync(eva);
        var page = await phone.NewPageAsync();
        await page.GotoAsync(fixture.SugaryUrl);
        var words = page.GetByPlaceholder("Optional. For example", new PageGetByPlaceholderOptions { Exact = false });
        await words.FillAsync($"soup {tag}", new LocatorFillOptions { Timeout = 60_000 });
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Settings" }).ClickAsync();
        var female = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Woman" });
        await female.ClickAsync();
        await Assertions.Expect(female).ToHaveAttributeAsync("aria-pressed", "true", new LocatorAssertionsToHaveAttributeOptions { Timeout = 30_000 });
        var away = true;
        await page.RouteAsync(url => new Uri(url).AbsolutePath is "/api/session" or "/api/profile",
            route => away ? route.AbortAsync() : route.ContinueAsync());

        await page.ReloadAsync();
        await Assertions.Expect(page.GetByText("could not be read")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(female).ToHaveCountAsync(0);
        away = false;

        await Assertions.Expect(female).ToHaveAttributeAsync("aria-pressed", "true", new LocatorAssertionsToHaveAttributeOptions { Timeout = 30_000 });
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Meal", Exact = true }).First.ClickAsync();
        await Assertions.Expect(words).ToHaveValueAsync($"soup {tag}", new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 });
    }

    // The tab she was on is one the profile, once read, does not show: a man's has no Cycle, and the page was left blank.
    private async Task ATabTheProfileTakesAwayOnceItIsRead_GivesWayToTheFirstOne()
    {
        var dani = await fixture.AccountForAsync(fixture.NextUserIndex());
        await using var phone = await PhoneAsync(dani);
        var page = await phone.NewPageAsync();
        var away = true;
        await page.RouteAsync(url => new Uri(url).AbsolutePath is "/api/profile",
            route => away ? route.AbortAsync() : JsonAsync(route, new JsonObject { ["sex"] = "male", ["measurements"] = new JsonArray() }));
        await page.GotoAsync($"{fixture.SugaryUrl}/#cycle");
        var on = page.Locator(".tabs .tab-on");
        await Assertions.Expect(on).ToHaveTextAsync("Cycle", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });

        away = false;

        await Assertions.Expect(on).ToHaveTextAsync("Meal", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
        await Assertions.Expect(page.GetByPlaceholder("Optional. For example", new PageGetByPlaceholderOptions { Exact = false })).ToBeVisibleAsync();
    }

    // A period that could not be read left the last one's curve and figures under its name.
    private async Task APeriodThatCouldNotBeRead_ShowsNoOtherPeriodsFigures()
    {
        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        await using var phone = await PhoneAsync(eva);
        var page = await phone.NewPageAsync();
        await page.RouteAsync("**/api/glucose/**", route => route.Request.Url switch
        {
            var url when url.Contains("/current", StringComparison.Ordinal) => JsonAsync(route, new JsonObject
            {
                ["reading"] = new JsonObject { ["at"] = Now(-2), ["mgPerDl"] = 120, ["trend"] = "steady", ["ageSeconds"] = 120 },
                ["link"] = null, ["canLink"] = true, ["unit"] = "mgdl", ["targetLow"] = 70, ["targetHigh"] = 180
            }),
            var url when url.Contains("/statistics?days=7", StringComparison.Ordinal) => route.AbortAsync(),
            var url when url.Contains("/statistics", StringComparison.Ordinal) => JsonAsync(route, new JsonObject
            {
                ["days"] = 1, ["from"] = Now(-1440), ["to"] = Now(0), ["targetLow"] = 70, ["targetHigh"] = 180, ["count"] = 2,
                ["coverage"] = 0.9, ["mean"] = 120, ["gmi"] = 6.2, ["cv"] = 0.2, ["veryLow"] = 0, ["low"] = 0, ["inRange"] = 1,
                ["high"] = 0, ["veryHigh"] = 0, ["lowest"] = null, ["highest"] = null
            }),
            _ => JsonAsync(route, new JsonObject
            {
                ["from"] = Now(-1440), ["to"] = Now(0), ["bucketMinutes"] = null,
                ["points"] = new JsonArray(new JsonObject { ["at"] = Now(-7), ["mgPerDl"] = 118 }, new JsonObject { ["at"] = Now(-2), ["mgPerDl"] = 120 })
            })
        });
        await page.GotoAsync($"{fixture.SugaryUrl}/#glucose");
        await Assertions.Expect(page.Locator(".glucose-chart")).ToHaveCountAsync(1, Patient);
        await Assertions.Expect(page.Locator(".glucose-bands")).ToHaveCountAsync(1, Patient);

        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "7 d", Exact = true }).ClickAsync();

        await Assertions.Expect(page.Locator(".notice-error")).ToHaveCountAsync(1, Patient);
        await Assertions.Expect(page.Locator(".glucose-bands")).ToHaveCountAsync(0, Patient);
        await Assertions.Expect(page.Locator(".glucose-chart")).ToHaveCountAsync(0, Patient);
    }

    private static LocatorAssertionsToHaveCountOptions Patient { get; } = new() { Timeout = 30_000 };

    private static string Now(int minutes) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("O", CultureInfo.InvariantCulture);

    private static Task JsonAsync(IRoute route, JsonObject body) =>
        route.FulfillAsync(new RouteFulfillOptions { Status = 200, ContentType = "application/json", Body = body.ToJsonString() });

    private static async Task<string> MealAsync(HttpClient api, string name)
    {
        var created = await api.PostAsJsonAsync("/api/meals", new JsonObject
        {
            ["eatenAt"] = Now(-10),
            ["outcome"] = "unknown",
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = name, ["carbsLow"] = 20, ["carbs"] = 20, ["carbsHigh"] = 20, ["source"] = "manual"
            })
        });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonNode>())!["id"]!.GetValue<string>();
    }

    private HttpClient ApiOf(Account person)
    {
        var api = new HttpClient { BaseAddress = new Uri(fixture.SugaryUrl) };
        foreach (var (name, value) in Headers(person))
        {
            api.DefaultRequestHeaders.Add(name, value);
        }

        return api;
    }

    private async Task<IBrowserContext> PhoneAsync(Account person) =>
        await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            ServiceWorkers = ServiceWorkerPolicy.Block,
            ExtraHTTPHeaders = Headers(person)
        });

    private static Dictionary<string, string> Headers(Account person) => new()
    {
        [ForwardedAccount.UserHeader] = person.UserId,
        [ForwardedAccount.TenantHeader] = person.TenantId,
        [ForwardedAccount.RolesHeader] = "member",
        [ForwardedAccount.AssertionHeader] = TestAssertions.Of(person, SugaryChannel.ChannelId)
    };
}