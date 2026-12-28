using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The household's limits on its apps in the admin area, the daily caps on their asks and their storage: an owner sets the household's limit
// and finds it saved as it opens the page again, in the stack's second household (a limit of the home's is read by every
// app turn of it), put back as found; and sets a published app's own limit and removes one kept for an app no
// longer listed, against an answer routed in place of the admin API's, since the stack's households publish
// no apps. What a limit does to an ask is the origin's seam (AppAskCapsOverTheWireTests); the merge, bounds
// and apps of the household the admin API's (HouseholdAppLimitsAdminTests). And the apps an agent built, as the
// question before removing it names them, answered the same way.
[Collection(WebChatE2ECollections.Members)]
[Trait("Category", "E2E")]
public class HouseholdAppsE2ETests(WebChatE2EFixture fixture)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private const string HouseholdLimit = "Asks per day, each app, whole household";

    [SkippableFact]
    public async Task AnOwner_SetsTheHouseholdsLimit_AndFindsItSaved()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await OwnersPage.RunAsync(fixture, async page =>
        {
            // A value of this run's, so an earlier run's save is never what is found.
            var limit = Random.Shared.Next(1, 9_999).ToString();
            try
            {
                await OwnersPage.OpenAsync(fixture, page, "Apps");
                var field = page.GetByRole(AriaRole.Spinbutton, new PageGetByRoleOptions { Name = HouseholdLimit });
                await Assertions.Expect(field).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
                await field.FillAsync(limit);
                await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Save limits" }).ClickAsync();
                await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Saved.");

                await OwnersPage.OpenAsync(fixture, page, "Apps");

                await Assertions.Expect(field).ToHaveValueAsync(limit, new LocatorAssertionsToHaveValueOptions { Timeout = 60_000 });
            }
            finally
            {
                await PutBackAsync(page);
            }
        }, elsewhere: true);
    }

    // The asks and the storage limits are a form each, on one page: in both a published app's limit is set and
    // one kept for an app no longer listed is removed, against answers routed in place of the admin API's.
    [SkippableFact]
    public async Task AnOwner_SetsAnAppsOwnLimits_OfAsksAndOfStorage_AndRemovesOneKeptForAnAppNoLongerListed()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await OwnersPage.RunAsync(fixture, async page =>
        {
            AdminCappedApp[] published =
            [
                new("a1b2c3", "Glucose today", "#e9601f", "Ana", "https://glucose-a1b2c3.apps.test/"),
                new("d4e5f6", "Carbs", "#2a9d8f", "", "https://carbs-d4e5f6.apps.test/")
            ];
            var asksSaved = await AnswerAsync(page, AdminProtocol.AppAsks, new AdminAppAsks(
                new AppAsksSection { DailyCap = 50, Apps = new Dictionary<string, int> { ["d4e5f6"] = 5, ["g7h8i9"] = 2 } }, published));
            var storageSaved = await AnswerAsync(page, AdminProtocol.AppStorage, new AdminAppStorage(
                new AppStorageSection { Apps = new Dictionary<string, int> { ["d4e5f6"] = 2048, ["g7h8i9"] = 100 } }, published));

            await OwnersPage.OpenAsync(fixture, page, "Apps");
            var storage = page.GetByRole(AriaRole.Form, new PageGetByRoleOptions { Name = "The household's app storage limits" });
            var asks = page.GetByRole(AriaRole.Form, new PageGetByRoleOptions { Name = "The household's app limits" });
            static ILocator limitOf(ILocator form, string app) =>
                form.GetByRole(AriaRole.Article, new LocatorGetByRoleOptions { Name = app }).GetByRole(AriaRole.Spinbutton);

            await Assertions.Expect(limitOf(asks, "Glucose today")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
            await Assertions.Expect(page.GetByRole(AriaRole.Spinbutton, new PageGetByRoleOptions { Name = HouseholdLimit })).ToHaveValueAsync("50");
            await Assertions.Expect(asks.GetByRole(AriaRole.Article, new LocatorGetByRoleOptions { Name = "Glucose today" })).ToContainTextAsync("Made by Ana");
            await Assertions.Expect(asks.GetByRole(AriaRole.Article, new LocatorGetByRoleOptions { Name = "Carbs" })).ToContainTextAsync("Made by a former member");
            await Assertions.Expect(limitOf(asks, "Carbs")).ToHaveValueAsync("5");
            await Assertions.Expect(limitOf(asks, "g7h8i9")).ToHaveValueAsync("2");
            await Assertions.Expect(limitOf(storage, "Carbs")).ToHaveValueAsync("2048");

            foreach (var (form, limit, save) in new[] { (asks, "0", "Save limits"), (storage, "4096", "Save storage limits") })
            {
                await Assertions.Expect(limitOf(form, "g7h8i9")).ToBeDisabledAsync();
                await limitOf(form, "Glucose today").FillAsync(limit);
                await Assertions.Expect(limitOf(form, "Glucose today")).ToHaveValueAsync(limit);
                await form.GetByRole(AriaRole.Article, new LocatorGetByRoleOptions { Name = "g7h8i9" })
                    .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove its limit" }).ClickAsync();
                await Assertions.Expect(limitOf(form, "g7h8i9")).ToHaveValueAsync("");
                await form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = save }).ClickAsync();
            }

            var body = await asksSaved.WaitAsync(TimeSpan.FromSeconds(30));
            Caps(body).ShouldBe([("a1b2c3", 0), ("d4e5f6", 5)]);
            ((int)body["dailyCap"]!).ShouldBe(50);
            Caps(body[AdminEdit.Loaded]!).ShouldBe([("d4e5f6", 5), ("g7h8i9", 2)]);
            body = await storageSaved.WaitAsync(TimeSpan.FromSeconds(30));
            Caps(body).ShouldBe([("a1b2c3", 4096), ("d4e5f6", 2048)]);
            Caps(body[AdminEdit.Loaded]!).ShouldBe([("d4e5f6", 2048), ("g7h8i9", 100)]);
        }, elsewhere: true);
    }

    // The question before an agent is removed waits for the apps it built and names them, so nobody confirms
    // without being told. Its words are AgentAppsTextTests', whose apps they are AgentRemovalTests'.
    [SkippableFact]
    public async Task AnOwnerRemovingAnAgent_IsToldTheAppsThatStopWithIt_BeforeTheyCanConfirm()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await OwnersPage.RunAsync(fixture, async page =>
        {
            await AnswerAsync(page, AdminProtocol.Agents, new AdminAgents("jonas",
            [
                new AdminAgent("jonas", "Jonas", null, "jonas", null, "a/model"), new AdminAgent("jonas-2", "Chef", null, "jonas", null, "a/model")
            ], [], 4000));
            var lookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await page.RouteAsync(url => new Uri(url).AbsolutePath == AdminProtocol.AgentApps("jonas-2"), async route =>
            {
                await lookedUp.Task;
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 200, ContentType = "application/json",
                    Body = JsonSerializer.Serialize(new AdminAgentApps(["Carbs", "Lights"]), _json)
                });
            });

            await OwnersPage.OpenAsync(fixture, page, "Agents");
            await page.GetByRole(AriaRole.Article, new PageGetByRoleOptions { Name = "Chef" })
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove", Exact = true })
                .ClickAsync(new LocatorClickOptions { Timeout = 60_000 });
            var question = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Remove Chef" });
            var confirm = question.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove Chef" });
            await Assertions.Expect(question).ToContainTextAsync("Looking up the apps it built");
            await Assertions.Expect(confirm).ToBeDisabledAsync();

            lookedUp.SetResult();

            await Assertions.Expect(question).ToContainTextAsync("The apps it built, Carbs and Lights, will stop reading and writing");
            await Assertions.Expect(confirm).ToBeEnabledAsync();
        }, elsewhere: true);
    }

    // The admin API's answer to the page, the same after a save, and what the page saved.
    private static async Task<Task<JsonNode>> AnswerAsync<T>(IPage page, string path, T answer) where T : class
    {
        var sent = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync(url => new Uri(url).AbsolutePath == path, async route =>
        {
            var saving = route.Request.Method == "PUT";
            if (saving)
            {
                sent.TrySetResult(JsonNode.Parse(route.Request.PostData!)!);
            }

            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = saving
                    ? JsonSerializer.Serialize(new AdminSaved<T>(answer, null), _json)
                    : JsonSerializer.Serialize(answer, _json)
            });
        });
        return sent.Task;
    }

    private static IReadOnlyList<(string, int)> Caps(JsonNode section) =>
        [.. section["apps"]!.AsObject().Select(cap => (cap.Key, (int)cap.Value!)).OrderBy(cap => cap.Key)];

    // The second household's limit back to none, through the API the page calls, whatever the page got to.
    private async Task PutBackAsync(IPage page)
    {
        var headers = new Dictionary<string, string>
        {
            [AdminProtocol.RequestHeader] = AdminProtocol.RequestHeaderValue, ["Accept"] = "application/json"
        };
        var read = await page.APIRequest.GetAsync(Url(AdminProtocol.AppAsks), new APIRequestContextOptions { Headers = headers });
        if (!read.Ok)
        {
            return;
        }

        var caps = JsonSerializer.Deserialize<AdminAppAsks>(await read.TextAsync(), _json)!.Caps;
        await page.APIRequest.PutAsync(Url(AdminProtocol.AppAsks), new APIRequestContextOptions
        {
            Headers = new Dictionary<string, string>(headers) { ["Content-Type"] = "application/json" },
            Data = JsonSerializer.Serialize(caps with { DailyCap = null }, _json)
        });
    }

    private string Url(string path) => new Uri(new Uri(fixture.WebChatUrl), path).ToString();
}