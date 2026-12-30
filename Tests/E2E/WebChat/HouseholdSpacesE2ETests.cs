using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The household's spaces and features in the admin area: an owner adds a space
// with its colour and the agent it opens on, edits it, finds it in the chat client as saved, and
// removes it.
//
// Every person this stack signs in is in the home household, which every collection runs under: the
// space this test adds is its own, tagged, and removed by it — through the API should the page not get
// that far — and the home's spaces are saved as the page loaded them. A feature is read by every turn,
// so the features page is opened and never saved here; what a toggle does to a turn is the admin API's
// seam (HouseholdFeaturesAdminTests), and where a removed space's topics are listed is the hub's
// (ChatHubSpacesTests).
[Collection(WebChatE2ECollections.Admin)]
[Trait("Category", "E2E")]
public class HouseholdSpacesE2ETests(WebChatE2EFixture fixture)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    [SkippableFact]
    public async Task AnOwner_AddsASpace_EditsIt_FindsItInTheChat_AndRemovesIt()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..6];
        var (slug, added, renamed) = ($"e2e-{tag}", $"Attic {tag}", $"Cellar {tag}");
        await OwnersPage.RunAsync(fixture, async page =>
        {
            try
            {
                await OpenSpacesAsync(page);
                // The address follows the name until its owner writes one.
                await page.Locator("input[name=newSpaceName]").FillAsync(added);
                await Assertions.Expect(page.Locator("input[name=newSpaceSlug]")).ToHaveValueAsync($"attic-{tag}");
                await page.Locator("input[name=newSpaceSlug]").FillAsync(slug);
                await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add space" }).ClickAsync();
                var space = await OwnersPage.OpenRowAsync(page, added);
                await space.Locator("input[name=accentColor]").FillAsync("#2a9d8f");
                await space.Locator("select[name=defaultAgent]").SelectOptionAsync("test-agent");
                await SaveAsync(page);

                await OpenSpacesAsync(page);
                space = await OwnersPage.OpenRowAsync(page, added);
                await Assertions.Expect(space.Locator("input[name=accentColor]")).ToHaveValueAsync("#2a9d8f");
                await space.Locator("input[name=spaceName]").FillAsync(renamed);
                await space.Locator("input[name=accentColor]").FillAsync("#8338ec");
                await space.Locator("select[name=defaultAgent]").SelectOptionAsync("vision-agent");
                await SaveAsync(page);

                await ExpectSpaceAsync(page, slug, renamed, "#8338ec", "Vision Agent");

                await OpenSpacesAsync(page);
                space = await OwnersPage.OpenRowAsync(page, renamed);
                await space.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove" }).ClickAsync();
                await Assertions.Expect(space).ToHaveCountAsync(0);
                await SaveAsync(page);
                await OpenSpacesAsync(page);
                await Assertions.Expect(space).ToHaveCountAsync(0);
            }
            finally
            {
                await RemoveSpacesTaggedAsync(page, slug);
            }
        });
    }

    // What the household may turn on, and then, in the same app: the stack's Kilo Kitchen opens on Vision
    // Agent, so removing that agent is refused, and the page says why with the question closed (it stayed
    // open over the refusal, asking again for what had just been refused).
    [SkippableFact]
    public async Task AnOwner_IsShownTheHouseholdsFeatures_AndRemovingTheAgentASpaceOpensOn_IsRefused_AndTheQuestionCloses()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await OwnersPage.RunAsync(fixture, async page =>
        {
            await OwnersPage.OpenAsync(fixture, page, "Features");

            var toggles = page.GetByRole(AriaRole.Checkbox);
            // Six the owners set, and apps, which they see and only the operator sets.
            await Assertions.Expect(toggles).ToHaveCountAsync(7, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
            await Assertions.Expect(page.GetByRole(AriaRole.Checkbox, new PageGetByRoleOptions { Name = "Memory" })).ToBeVisibleAsync();
            // A checkbox is named by its label and its hint together, so Apps is the one whose name begins so.
            await Assertions.Expect(page.GetByRole(AriaRole.Checkbox, new PageGetByRoleOptions { NameRegex = new Regex("^Apps ") })).ToBeDisabledAsync();
            // Saving is offered with something to save, and so is going back to what is saved.
            var save = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Save changes" });
            await Assertions.Expect(save).ToHaveCountAsync(0);
            var memory = page.GetByRole(AriaRole.Checkbox, new PageGetByRoleOptions { NameRegex = new Regex("^Memory ") });
            var on = await memory.IsCheckedAsync();
            await memory.ClickAsync();
            await Assertions.Expect(save).ToBeEnabledAsync();
            await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Discard" }).ClickAsync();
            await Assertions.Expect(save).ToHaveCountAsync(0);
            (await memory.IsCheckedAsync()).ShouldBe(on);

            await OwnersPage.OpenAsync(fixture, page, "Agents");
            var agent = await OwnersPage.OpenRowAsync(page, "Vision Agent");
            await agent.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove", Exact = true })
                .ClickAsync(new LocatorClickOptions { Timeout = 60_000 });
            var question = agent.GetByRole(AriaRole.Group, new LocatorGetByRoleOptions { Name = "Remove Vision Agent" });
            await question.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove Vision Agent" }).ClickAsync();

            await Assertions.Expect(page.GetByText("opens on Vision Agent")).ToBeVisibleAsync();
            await Assertions.Expect(question).ToHaveCountAsync(0);
            await Assertions.Expect(agent).ToBeVisibleAsync();
        });
    }

    private async Task OpenSpacesAsync(IPage page)
    {
        await OwnersPage.OpenAsync(fixture, page, "Spaces");
        await Assertions.Expect(page.GetByRole(AriaRole.Article).First)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
    }

    private static async Task SaveAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Save changes" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Saved.");
    }

    // What a person sees of the space in the chat: its name in the title, its colour, and the agent it
    // opens on for someone who never picked one there. In a tab of its own, left before the space is removed.
    private async Task ExpectSpaceAsync(IPage owners, string slug, string name, string colour, string agent)
    {
        var page = await owners.Context.NewPageAsync();
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.DefaultSpaceUrl + slug);
        await Assertions.Expect(page.Locator(".agent-seg.on:visible").First)
            .ToContainTextAsync(agent, new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
        await Assertions.Expect(page).ToHaveTitleAsync(new Regex($"{Regex.Escape(name)}$"));
        await page.WaitForFunctionAsync(
            "color => getComputedStyle(document.documentElement).getPropertyValue('--space-accent').trim() === color",
            colour);
        await page.CloseAsync();
    }

    // The test's own space, removed as the page would remove it, whatever state the page got to.
    private async Task RemoveSpacesTaggedAsync(IPage page, string slug)
    {
        var headers = new Dictionary<string, string>
        {
            [AdminProtocol.RequestHeader] = AdminProtocol.RequestHeaderValue, ["Accept"] = "application/json"
        };
        var listed = await page.APIRequest.GetAsync(Url(AdminProtocol.Spaces), new APIRequestContextOptions { Headers = headers });
        if (!listed.Ok)
        {
            return;
        }

        var spaces = JsonSerializer.Deserialize<AdminSpaces>(await listed.TextAsync(), _json)!;
        if (spaces.Spaces.All(s => s.Slug != slug))
        {
            return;
        }

        await page.APIRequest.PutAsync(Url(AdminProtocol.Spaces), new APIRequestContextOptions
        {
            Headers = new Dictionary<string, string>(headers) { ["Content-Type"] = "application/json" },
            Data = JsonSerializer.Serialize(new SpacesSection { Spaces = [.. spaces.Spaces.Where(s => s.Slug != slug)] }, _json)
        });
    }

    private string Url(string path) => new Uri(new Uri(fixture.WebChatUrl), path).ToString();
}