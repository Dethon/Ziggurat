using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The admin area's servers page in the chat client: an owner adds a server by
// name and is shown its tunnel credential once, sees it listed offline — the stack's real agent is
// asked, and no tunnel of it is open — and revokes its credential, after which it is gone.
//
// The server is the test's own, named with its tag in the second household: no agent definition names
// it, so no turn is touched. A server connecting with the credential shown, and a revocation closing
// its tunnel, are the admin API's seam against the real relay (HouseholdServersAdminTests).
[Collection(WebChatE2ECollections.Members)]
[Trait("Category", "E2E")]
public class HouseholdServersE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task AnOwner_AddsAServer_IsShownItsCredentialOnce_AndRevokesIt()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..6];
        var name = $"e2e-{tag}";
        await OwnersPage.RunAsync(fixture, async page =>
        {
            await OwnersPage.OpenAsync(fixture, page, "Servers");
            await page.Locator("input[name=serverName]").FillAsync(name, new LocatorFillOptions { Timeout = 30_000 });
            await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Mint its credential" }).ClickAsync();

            var minted = page.GetByRole(AriaRole.Region, new PageGetByRoleOptions { Name = "New credential" });
            await Assertions.Expect(minted).ToContainTextAsync($"The tunnel credential for {name}");
            var credential = await minted.Locator("[data-server-credential]").TextContentAsync();
            credential.ShouldNotBeNull().Trim().Length.ShouldBeGreaterThan(40);
            var server = page.GetByRole(AriaRole.Article, new PageGetByRoleOptions { Name = name, Exact = true });
            await Assertions.Expect(server.Locator("[data-server-state]")).ToHaveTextAsync("Offline");

            await OwnersPage.OpenAsync(fixture, page, "Servers");
            await OwnersPage.OpenRowAsync(page, name);
            await Assertions.Expect(server).ToContainTextAsync("Credential minted", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new PageGetByRoleOptions { Name = "New credential" })).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("body")).Not.ToContainTextAsync(credential.Trim());

            await server.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Revoke", Exact = true }).ClickAsync();
            await server.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Revoke the credential" }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Revoked.");
            await Assertions.Expect(server).ToHaveCountAsync(0);
        }, elsewhere: true);
    }
}