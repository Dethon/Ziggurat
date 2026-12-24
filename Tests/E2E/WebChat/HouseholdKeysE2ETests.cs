using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs.Admin;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The admin area's keys page in the chat client (seam 2 of Tenants 4c), its keys put to a stub of
// their providers that the stack runs in process and never a real one.
//
// Every person this stack signs in is in the home household, whose turns every collection runs, so no
// key is saved here: a key the provider rejects is the one an owner submits, and it changes nothing.
// What a saved key, an unchecked one and a key failing in a turn do is the admin API's seam
// (KeysAdminTests). The home's agents run on the deployment's key, so its owners never land on the
// page; an owner whose household has none is shown here by the answer such a household's keys get.
[Collection(WebChatE2ECollections.Admin)]
[Trait("Category", "E2E")]
public partial class HouseholdKeysE2ETests(WebChatE2EFixture fixture)
{
    // A household with no OpenRouter key of its own: its agents refuse every turn until it has one, so
    // its owner is taken to the keys page as the chat loads, and told why there.
    [SkippableFact]
    public async Task AnOwnerWhoseHouseholdHasNoKey_LandsOnTheKeysPage()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var owner = $"Owner {Guid.NewGuid().ToString("N")[..4]}";
        var page = await fixture.CreatePageSignedInAsync(await OwnerSessionAsync(owner));
        await page.RouteAsync($"**{AdminProtocol.Keys}", async route =>
        {
            var answered = await route.FetchAsync();
            var keys = JsonNode.Parse(await answered.TextAsync())!.AsObject();
            keys["paysWithDeploymentKey"] = false;
            keys["isHome"] = false;
            keys["openRouter"] = null;
            keys["needsOpenRouterKey"] = true;
            await route.FulfillAsync(new RouteFulfillOptions { Response = answered, Body = keys.ToJsonString() });
        });

        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);

        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/admin/keys$"), new PageAssertionsToHaveURLOptions { Timeout = 60_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Note))
            .ToContainTextAsync("answer nobody until it has an OpenRouter key", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
    }

    // Keys its providers reject, submitted, are refused with why, and nothing is saved. A box behind the
    // household's router: the owner picks the tenant kit, is told what to set up and asked for nothing else,
    // and the box saved so is shown by its forwarder's tunnel's state. Nothing is saved here (the home's turns
    // run beside this test): the box's read and its save are answered in place.
    [SkippableFact]
    public async Task AnOwner_SubmitsKeysTheirProvidersReject_AndIsToldWhy_AndChoosesTheTenantKitForTheLemonadeBox()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var owner = $"Owner {Guid.NewGuid().ToString("N")[..4]}";
        var page = await fixture.CreatePageSignedInAsync(await OwnerSessionAsync(owner));
        string? sent = null;
        await page.RouteAsync($"**{AdminProtocol.Keys}", async route =>
        {
            var answered = await route.FetchAsync();
            var keys = JsonNode.Parse(await answered.TextAsync())!.AsObject();
            keys["lemonade"] = JsonNode.Parse("""{ "apiUrl": null, "status": null, "throughKit": true, "connection": "Connected" }""");
            await route.FulfillAsync(new RouteFulfillOptions { Response = answered, Body = keys.ToJsonString() });
        });
        await page.RouteAsync($"**{AdminProtocol.LemonadeBox}", async route =>
        {
            sent = route.Request.PostData;
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 400,
                ContentType = "application/json",
                Body = """{ "message": "The Lemonade box was not saved: answered by the test.", "problems": [] }"""
            });
        });
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await Assertions.Expect(page.Locator(".signed-in-person"))
            .ToHaveAttributeAsync("title", owner, new LocatorAssertionsToHaveAttributeOptions { Timeout = 60_000 });
        // The home's owner stays in the chat: its agents run on the deployment's key.
        await Eventually.Settle();
        page.Url.ShouldNotContain("/admin/");

        await page.GetByLabel("Household settings").ClickAsync();
        await page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Keys" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/admin/keys$"), new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        var openRouter = page.Locator("form[aria-labelledby=admin-key-openrouter]");
        await Assertions.Expect(openRouter.Locator(".admin-key-status"))
            .ToHaveTextAsync("Not set", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
        await Assertions.Expect(openRouter).ToContainTextAsync("deployment's own key");

        await openRouter.Locator("input[name=openRouterKey]").FillAsync("sk-or-v1-a-key-nobody-issued-0123456789");
        await openRouter.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save" }).ClickAsync();

        await Assertions.Expect(openRouter.GetByRole(AriaRole.Alert))
            .ToHaveTextAsync("The OpenRouter key was not saved: OpenRouter refused it (401).");

        // Brave refuses a key with a 422 whose body says so, and the owner is told it was the key.
        var brave = page.Locator("form[aria-labelledby=admin-key-brave-search]");
        await Assertions.Expect(brave.Locator(".admin-key-status")).ToHaveTextAsync("Not set");
        await brave.Locator("input[name=braveSearchKey]").FillAsync("BSA-a-key-nobody-issued-0123456789");
        await brave.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save" }).ClickAsync();
        await Assertions.Expect(brave.GetByRole(AriaRole.Alert))
            .ToHaveTextAsync("The Brave Search key was not saved: Brave Search refused it (422).");

        await page.ReloadAsync();
        await Assertions.Expect(openRouter.Locator(".admin-key-status"))
            .ToHaveTextAsync("Not set", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
        await Assertions.Expect(brave.Locator(".admin-key-status")).ToHaveTextAsync("Not set");

        var lemonade = page.Locator("form[aria-labelledby=admin-key-lemonade]");
        await Assertions.Expect(lemonade.Locator(".admin-key-kit"))
            .ToHaveTextAsync("Through the tenant kit: connected", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });

        // It opens on the way the box is saved, asking for no address.
        await Assertions.Expect(lemonade.GetByLabel("Through the tenant kit")).ToBeCheckedAsync();
        await Assertions.Expect(lemonade.Locator("input[name=lemonadeUrl]")).ToHaveCountAsync(0);
        await Assertions.Expect(lemonade).ToContainTextAsync("--profile lemonade");
        await lemonade.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save" }).ClickAsync();

        await Assertions.Expect(lemonade.GetByRole(AriaRole.Alert))
            .ToHaveTextAsync("The Lemonade box was not saved: answered by the test.");
        JsonNode.Parse(sent!)!["throughKit"]!.GetValue<bool>().ShouldBeTrue();
        JsonNode.Parse(sent!)!["apiUrl"].ShouldBeNull();
    }

    // The home's ChatGPT plan: its owner leaves for OpenAI's page by a link, pastes back the address that
    // page ended on, and is shown the plan connected. Answered in place, as the box above is: a plan
    // connected here would pay for the turns running beside this test.
    [SkippableFact]
    public async Task AnOwner_ConnectsAChatGptPlan_ByTheAddressOpenAisPageEndsOn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreatePageSignedInAsync(await OwnerSessionAsync($"Owner {Guid.NewGuid().ToString("N")[..4]}"));
        JsonObject? keys = null;
        string? sent = null;
        await page.RouteAsync($"**{AdminProtocol.Keys}", async route =>
        {
            var answered = await route.FetchAsync();
            keys = JsonNode.Parse(await answered.TextAsync())!.AsObject();
            await route.FulfillAsync(new RouteFulfillOptions { Response = answered });
        });
        await page.RouteAsync($"**{AdminProtocol.ChatGptPlanStart}", route => route.FulfillAsync(new RouteFulfillOptions
        {
            ContentType = "application/json", Body = """{ "url": "https://openai.test/authorize?state=abc" }"""
        }));
        await page.RouteAsync($"**{AdminProtocol.ChatGptPlanFinish}", async route =>
        {
            sent = route.Request.PostData;
            var connected = keys!.DeepClone();
            connected["chatGptPlan"] = JsonNode.Parse(
                """{ "state": "Connected", "email": "ana@example.com", "connectedAt": "2026-12-13T12:00:00Z", "models": ["gpt-6-luna"] }""");
            await route.FulfillAsync(new RouteFulfillOptions
            {
                ContentType = "application/json", Body = new JsonObject { ["value"] = connected }.ToJsonString()
            });
        });
        await page.GotoAsync(new Uri(new Uri(fixture.WebChatUrl), "/admin/keys").ToString());

        var plan = page.Locator("form[aria-labelledby=admin-key-chatgpt]");
        await Assertions.Expect(plan.Locator(".admin-key-status"))
            .ToHaveTextAsync("Not connected", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });
        await Assertions.Expect(plan).ToContainTextAsync("for everyone in the household");
        await plan.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Connect a plan" }).ClickAsync();

        var leaving = plan.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Continue with ChatGPT" });
        await Assertions.Expect(leaving).ToHaveAttributeAsync("href", "https://openai.test/authorize?state=abc");
        await Assertions.Expect(leaving).ToHaveAttributeAsync("target", "_blank");
        await plan.Locator("input[name=chatGptAddress]").FillAsync("http://localhost:1455/callback?code=xyz&state=abc");
        await plan.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Connect", Exact = true }).ClickAsync();

        await Assertions.Expect(plan.Locator(".admin-key-status")).ToContainTextAsync("as ana@example.com");
        await Assertions.Expect(plan).ToContainTextAsync("Pays for gpt-6-luna");
        await Assertions.Expect(plan.Locator("input[name=chatGptAddress]")).ToHaveCountAsync(0);
        JsonNode.Parse(sent!)!["address"]!.GetValue<string>().ShouldBe("http://localhost:1455/callback?code=xyz&state=abc");
    }

    // Whether OpenRouter answers for OpenAI's models while there is a plan: saved as it is pressed, and put back
    // where the save does not go through. Answered in place, as connecting is.
    [SkippableFact]
    public async Task AnOwner_KeepsOpenRouterFromAnsweringForThePlan_ByItsCheckbox()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreatePageSignedInAsync(await OwnerSessionAsync($"Owner {Guid.NewGuid().ToString("N")[..4]}"));
        JsonObject? keys = null;
        List<string> sent = [];
        await page.RouteAsync($"**{AdminProtocol.Keys}", async route =>
        {
            keys = JsonNode.Parse(await (await route.FetchAsync()).TextAsync())!.AsObject();
            await route.FulfillAsync(new RouteFulfillOptions
            {
                ContentType = "application/json", Body = connected(allowsOpenRouter: true).ToJsonString()
            });
        });
        await page.RouteAsync($"**{AdminProtocol.ChatGptPlan}", route =>
        {
            sent.Add($"{route.Request.Method} {route.Request.PostData}");
            return route.FulfillAsync(sent.Count == 1
                ? new RouteFulfillOptions
                {
                    ContentType = "application/json",
                    Body = new JsonObject { ["value"] = connected(allowsOpenRouter: false) }.ToJsonString()
                }
                : new RouteFulfillOptions { Status = 503, ContentType = "application/json", Body = """{ "message": "Not now.", "problems": [] }""" });
        });
        await page.GotoAsync(new Uri(new Uri(fixture.WebChatUrl), "/admin/keys").ToString());

        var plan = page.Locator("form[aria-labelledby=admin-key-chatgpt]");
        var allows = plan.GetByRole(AriaRole.Checkbox, new LocatorGetByRoleOptions { NameRegex = new Regex("^Use OpenRouter for OpenAI's models") });
        await Assertions.Expect(allows).ToBeCheckedAsync(new LocatorAssertionsToBeCheckedOptions { Timeout = 60_000 });

        await allows.ClickAsync();
        await Assertions.Expect(plan).ToContainTextAsync("Saved.");
        await Assertions.Expect(allows).Not.ToBeCheckedAsync();

        await allows.ClickAsync();
        await Assertions.Expect(plan).ToContainTextAsync("Not now.");
        await Assertions.Expect(allows).Not.ToBeCheckedAsync();
        sent.ShouldBe(["""PUT {"allowsOpenRouter":false}""", """PUT {"allowsOpenRouter":true}"""]);

        JsonObject connected(bool allowsOpenRouter)
        {
            var answered = keys!.DeepClone().AsObject();
            answered["chatGptPlan"] = new JsonObject
            {
                ["state"] = "Connected", ["email"] = "ana@example.com", ["connectedAt"] = "2026-12-13T12:00:00Z",
                ["models"] = new JsonArray("gpt-6-luna", "gpt-6.3-astra"), ["allowsOpenRouter"] = allowsOpenRouter
            };
            return answered;
        }
    }

    // The stack's people are members; an owner is made for the test, as the operator's command makes one.
    private async Task<string> OwnerSessionAsync(string name)
    {
        return (await fixture.PersonAsync(name, "owner")).Session;
    }
}