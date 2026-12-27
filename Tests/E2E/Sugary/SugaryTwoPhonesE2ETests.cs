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

// One person's two phones open on one record, one saving before the other. No model is asked.
[Collection(WebChatE2ECollections.Sugary)]
[Trait("Category", "E2E")]
public class SugaryTwoPhonesE2ETests(WebChatE2EFixture fixture)
{
    // One corrected a dose's units and saved, then the other — whose sheet had opened before — added a
    // note and saved, and the units were back to what that sheet had loaded, a dose she did not take on
    // record with nobody told. Each sheet sends what it opened with, and only what it changed is laid
    // over the dose.
    [SkippableFact]
    public async Task TwoPhonesEditingOneDose_EachChangeStands()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        // Seconds past the minute, as a dose saved with one tap has: the sheet shows it to the minute.
        var takenAt = PastTheMinute(DateTimeOffset.UtcNow.AddMinutes(-30));
        var created = await api.PostAsJsonAsync("/api/doses", new JsonObject
        {
            ["takenAt"] = takenAt.ToString("O", CultureInfo.InvariantCulture),
            ["units"] = 6,
            ["kind"] = "rapid",
            ["note"] = $"lunch {tag}"
        });
        created.EnsureSuccessStatusCode();
        var dose = (await created.Content.ReadFromJsonAsync<JsonNode>())!["id"]!.GetValue<string>();

        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        await using var phone = await PhoneAsync(browser, eva);
        await using var tablet = await PhoneAsync(browser, eva);
        var first = await DoseSheetAsync(phone, tag);
        var second = await DoseSheetAsync(tablet, tag);

        await first.GetByLabel("Units").FillAsync("7");
        await SaveAsync(first, "Save dose");
        await ClosedAsync(first);

        await second.GetByLabel("Note").FillAsync($"lunch {tag}, then a walk");
        await SaveAsync(second, "Save dose");
        await ClosedAsync(second);

        var saved = (await api.GetFromJsonAsync<JsonArray>("/api/doses"))!
            .Single(d => d!["id"]!.GetValue<string>() == dose)!;
        saved["units"]!.GetValue<double>().ShouldBe(7, "the second sheet's save put back the units it had loaded");
        saved["note"]!.GetValue<string>().ShouldBe($"lunch {tag}, then a walk");
        DateTimeOffset.Parse(saved["takenAt"]!.GetValue<string>(), CultureInfo.InvariantCulture)
            .ShouldBe(takenAt, "neither sheet changed when it was taken");
    }

    // Both changed one day's flow, and the second is refused: its sheet read the day again and still held
    // what it had opened with, so the next save put back the flow and symptoms the first had written,
    // which nobody had touched on it. The sheet shows the day as it is now instead, and only what is
    // changed from there goes out.
    [SkippableFact]
    public async Task ADayBothPhonesChanged_IsShownAsItIsNow_AndTheNextSaveKeepsIt()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        await using var phone = await PhoneAsync(browser, eva);
        await using var tablet = await PhoneAsync(browser, eva);
        var first = await TodaysSheetAsync(phone);
        await TapAsync(first, "Light");
        await SaveAsync(first, "Save");
        await ClosedAsync(first);
        var second = await TodaysSheetAsync(tablet);
        await PressedAsync(second, "Light", true);

        await first.Locator(".calendar-day-today").ClickAsync();
        await TapAsync(first, "Heavy");
        await TapAsync(first, "Cramps");
        await SaveAsync(first, "Save");
        await ClosedAsync(first);

        await TapAsync(second, "Medium");
        await SaveAsync(second, "Save");
        await PressedAsync(second, "Heavy", true);
        await PressedAsync(second, "Medium", false);
        await PressedAsync(second, "Cramps", true);
        await SaysItChangedAsync(second);

        await TapAsync(second, "Headache");
        await SaveAsync(second, "Save");
        await ClosedAsync(second);

        var day = (await api.GetFromJsonAsync<JsonArray>("/api/day-notes"))!.ShouldHaveSingleItem()!;
        day["flow"]!.GetValue<string>().ShouldBe("heavy", "the second phone put back a flow nobody touched on it");
        day["symptoms"]!.AsArray().Select(s => s!.GetValue<string>()).ShouldBe(["cramps", "headache"]);
    }

    // The day goes before the period recorded from its sheet, so a day refused stops there: nothing is
    // recorded behind a message about something else.
    [SkippableFact]
    public async Task APeriodRecordedFromADayTheOtherPhoneChanged_WaitsForTheDayToBeSeen()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        await using var phone = await PhoneAsync(browser, eva);
        await using var tablet = await PhoneAsync(browser, eva);
        var first = await TodaysSheetAsync(phone);
        var second = await TodaysSheetAsync(tablet);
        await TapAsync(first, "Light");
        await SaveAsync(first, "Save");
        await ClosedAsync(first);

        await TapAsync(second, "Heavy");
        await TapAsync(second, "My period started this day");
        await PressedAsync(second, "Light", true);
        await SaysItChangedAsync(second);
        (await api.GetFromJsonAsync<JsonArray>("/api/periods"))!.ShouldBeEmpty();

        await TapAsync(second, "My period started this day");
        await ClosedAsync(second);
        (await api.GetFromJsonAsync<JsonArray>("/api/periods"))!.ShouldHaveSingleItem();
        (await api.GetFromJsonAsync<JsonArray>("/api/day-notes"))!.ShouldHaveSingleItem()!["flow"]!.GetValue<string>().ShouldBe("light");
    }

    // A meal's note alone, changed on both phones. The first's save cut the meal's time to the minute, so
    // the dose taken with it, still at its second, was no longer drawn under it; and the second's refusal
    // told her to close and open the meal again, which opened the same old one to be refused again.
    [SkippableFact]
    public async Task AMealsNoteBothPhonesChanged_IsShownAsItIsNow_InTheListTooAndItsTimeKeepsItsSeconds()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        var eatenAt = PastTheMinute(DateTimeOffset.UtcNow.AddMinutes(-60));
        (await api.PostAsJsonAsync("/api/meals", new JsonObject
        {
            ["eatenAt"] = eatenAt.ToString("O", CultureInfo.InvariantCulture),
            ["notes"] = "one bowl",
            ["outcome"] = "unknown",
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = $"soup {tag}", ["carbsLow"] = 20, ["carbs"] = 20, ["carbsHigh"] = 20, ["source"] = "manual"
            }),
            ["dose"] = new JsonObject { ["units"] = 2 }
        })).EnsureSuccessStatusCode();

        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        await using var phone = await PhoneAsync(browser, eva);
        await using var tablet = await PhoneAsync(browser, eva);
        var first = await MealSheetAsync(phone, tag);
        var second = await MealSheetAsync(tablet, tag);

        await first.GetByLabel("Notes").FillAsync("two bowls");
        await SaveAsync(first, "Save changes");
        await ClosedAsync(first);
        await Assertions.Expect(first.Locator(".dose-attached")).ToHaveCountAsync(1);

        await second.GetByLabel("Notes").FillAsync("half a bowl");
        await SaveAsync(second, "Save changes");
        await Assertions.Expect(second.GetByLabel("Notes")).ToHaveValueAsync("two bowls");
        await SaysItChangedAsync(second);

        // Closed and opened again, the list behind it hands over the meal as it is now.
        await second.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Close" }).ClickAsync();
        await ClosedAsync(second);
        await second.Locator(".meal-row", new PageLocatorOptions { HasText = tag }).First.ClickAsync();
        await Assertions.Expect(second.GetByLabel("Notes")).ToHaveValueAsync("two bowls");
        await second.GetByLabel("Notes").FillAsync("two bowls, half left");
        await SaveAsync(second, "Save changes");
        await ClosedAsync(second);

        var meal = (await api.GetFromJsonAsync<JsonArray>("/api/meals"))!.ShouldHaveSingleItem()!;
        meal["notes"]!.GetValue<string>().ShouldBe("two bowls, half left");
        DateTimeOffset.Parse(meal["eatenAt"]!.GetValue<string>(), CultureInfo.InvariantCulture)
            .ShouldBe(eatenAt, "neither phone changed when it was eaten");
    }

    // A walk going on one phone, and the gym started from the other, whose log had not heard of it: it was
    // told to check the numbers, with no session on its screen to stop.
    [SkippableFact]
    public async Task ASessionStartedWhileOneRunsOnTheOtherPhone_IsRefusedOverTheOneRunning_WhichIsThenShown()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        await using var phone = await PhoneAsync(browser, eva);
        var page = await LogAsync(phone);
        await Assertions.Expect(page.Locator(".tile-exercise").First)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        (await api.PostAsJsonAsync("/api/exercise", new JsonObject
        {
            ["kind"] = "walk",
            ["startedAt"] = DateTimeOffset.UtcNow.AddMinutes(-20).ToString("O", CultureInfo.InvariantCulture)
        })).EnsureSuccessStatusCode();

        await page.Locator(".tile-exercise").Nth(1).ClickAsync();

        await Assertions.Expect(page.Locator(".notice-error"))
            .ToContainTextAsync("already a session going", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".exercise-running")).ToBeVisibleAsync();
        await page.Locator(".exercise-stop").ClickAsync();
        await Assertions.Expect(page.Locator(".exercise-running")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".notice-error")).ToHaveCountAsync(0);
    }

    // The meal a dose was for, deleted on the other phone while the dose was typed: what she typed stays, the
    // meal is off the sheet, and the dose is saved without it.
    [SkippableFact]
    public async Task ADoseForAMealTheOtherPhoneDeleted_SaysTheMealIsGone_AndIsThenSavedWithoutIt()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var eva = await fixture.AccountForAsync(fixture.NextUserIndex());
        using var api = ApiOf(eva);
        var created = await api.PostAsJsonAsync("/api/meals", new JsonObject
        {
            ["eatenAt"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O", CultureInfo.InvariantCulture),
            ["outcome"] = "unknown",
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = $"soup {tag}", ["carbsLow"] = 20, ["carbs"] = 20, ["carbsHigh"] = 20, ["source"] = "manual"
            })
        });
        created.EnsureSuccessStatusCode();
        var meal = (await created.Content.ReadFromJsonAsync<JsonNode>())!["id"]!.GetValue<string>();
        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        await using var phone = await PhoneAsync(browser, eva);
        var page = await LogAsync(phone);
        await page.Locator(".tile-dose").ClickAsync(new LocatorClickOptions { Timeout = 30_000 });
        var sheet = page.Locator("dialog[open]");
        await sheet.GetByLabel("Units").FillAsync("7");
        await sheet.GetByText($"soup {tag}").ClickAsync();
        (await api.DeleteAsync($"/api/meals/{meal}")).EnsureSuccessStatusCode();

        await SaveAsync(page, "Save dose");

        await Assertions.Expect(sheet.GetByRole(AriaRole.Alert))
            .ToContainTextAsync("isn't in your log any more", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
        await Assertions.Expect(sheet.GetByLabel("Units")).ToHaveValueAsync("7");
        await Assertions.Expect(sheet.GetByText($"soup {tag}")).ToHaveCountAsync(0);
        await SaveAsync(page, "Save dose");
        await ClosedAsync(page);
        var dose = (await api.GetFromJsonAsync<JsonArray>("/api/doses"))!.ShouldHaveSingleItem()!;
        dose["units"]!.GetValue<double>().ShouldBe(7);
        dose["mealIds"]!.AsArray().ShouldBeEmpty();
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

    private static DateTimeOffset PastTheMinute(DateTimeOffset at) =>
        at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMinute)).AddSeconds(37);

    private static Task TapAsync(IPage page, string chip) =>
        page.Locator("dialog[open]").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = chip }).ClickAsync();

    private static Task PressedAsync(IPage page, string chip, bool pressed) =>
        Assertions.Expect(page.Locator("dialog[open]").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = chip }))
            .ToHaveAttributeAsync("aria-pressed", pressed ? "true" : "false",
                new LocatorAssertionsToHaveAttributeOptions { Timeout = 30_000 });

    private static Task SaveAsync(IPage page, string save) =>
        page.Locator("dialog[open]").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = save, Exact = true })
            .ClickAsync();

    // Closed over the screen it was opened from: an app that broke down has no sheet either.
    private static async Task ClosedAsync(IPage page)
    {
        await Assertions.Expect(page.Locator("dialog"))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator("h1:visible").First).ToBeVisibleAsync();
    }

    // Said where she is looking: every field may just have changed under her.
    private static async Task SaysItChangedAsync(IPage page)
    {
        var said = page.Locator("dialog[open]").GetByRole(AriaRole.Alert);
        await Assertions.Expect(said).ToContainTextAsync("This is how it is now");
        await Assertions.Expect(said).ToBeInViewportAsync();
    }

    private async Task<IPage> TodaysSheetAsync(IBrowserContext phone)
    {
        var page = await phone.NewPageAsync();
        await page.GotoAsync($"{fixture.SugaryUrl}/#cycle");
        await page.Locator(".calendar-day-today").ClickAsync(new LocatorClickOptions { Timeout = 60_000 });
        return page;
    }

    private Task<IPage> MealSheetAsync(IBrowserContext phone, string tag) =>
        LogSheetAsync(phone, ".meal-row", tag, "Save changes");

    // A phone signed in as this person, as Sugary's proxy hands its requests on; no service worker,
    // which would answer the app's files out of the headers' sight.
    private static async Task<IBrowserContext> PhoneAsync(IBrowser browser, Account person) =>
        await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            ServiceWorkers = ServiceWorkerPolicy.Block,
            ExtraHTTPHeaders = Headers(person)
        });

    private Task<IPage> DoseSheetAsync(IBrowserContext phone, string tag) =>
        LogSheetAsync(phone, ".dose-row", tag, "Save dose");

    private async Task<IPage> LogSheetAsync(IBrowserContext phone, string row, string tag, string save)
    {
        var page = await LogAsync(phone);
        await page.Locator(row, new PageLocatorOptions { HasText = tag }).First
            .ClickAsync(new LocatorClickOptions { Timeout = 30_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = save }))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        return page;
    }

    private async Task<IPage> LogAsync(IBrowserContext phone)
    {
        var page = await phone.NewPageAsync();
        await page.GotoAsync(fixture.SugaryUrl);
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Log", Exact = true }).Last
            .ClickAsync(new LocatorClickOptions { Timeout = 60_000 });
        return page;
    }

    private static Dictionary<string, string> Headers(Account person) => new()
    {
        [ForwardedAccount.UserHeader] = person.UserId,
        [ForwardedAccount.TenantHeader] = person.TenantId,
        [ForwardedAccount.RolesHeader] = "member",
        [ForwardedAccount.AssertionHeader] = TestAssertions.Of(person, SugaryChannel.ChannelId)
    };
}