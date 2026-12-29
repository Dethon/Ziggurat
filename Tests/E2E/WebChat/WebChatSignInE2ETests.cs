using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// Signing in on the chat client's own pages: a signed-out browser that comes back as itself, and an
// enrollment link a worker from before answered. Each makes its own person.
[Collection(WebChatE2ECollections.SignIn)]
[Trait("Category", "E2E")]
public class WebChatSignInE2ETests(WebChatE2EFixture fixture)
{
    // An address is waited for as itself, never with the load event WaitForURL also waits for, which loaded
    // runs left unseen past its timeout (AppSpacesE2ETests): what the page shows next is asked of it anyway.
    private static readonly PageAssertionsToHaveURLOptions _arrives = new() { Timeout = 60_000 };

    // A browser that installed the chat client before sign-in existed holds a worker that answers
    // every navigation with its own cached app, so the passkey link the upgrade's migration prints
    // opened there showed the old app's "nothing at this address". That navigation is also what
    // fetches and activates the new worker, which then sends such a page on to the accounts page it
    // asked for, rather than leaving the person to guess that a reload would.
    [SkippableFact]
    public async Task AnEnrollmentLinkAnOldWorkerAnswered_ReachesEnrollmentOnceTheNewWorkerTakesOver()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var (_, created) = await fixture.AccountsAsync("create-user", "--name", $"Old-{Guid.NewGuid().ToString("N")[..4]}", "--webchat");
        var userId = Regex.Match(created, "user (?<id>[0-9a-f]+),").Groups["id"].Value;
        var (_, minted) = await fixture.AccountsAsync("mint-link", "--user", userId);
        var link = minted.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith("http", StringComparison.Ordinal));

        // The worker a master deployment shipped, as far as this needs it: every navigation is its app.
        // Installed on a profile of its own, by a browser that routes its script to it.
        const string oldWorker = """
                                 self.addEventListener('install', e => {
                                   self.skipWaiting();
                                   e.waitUntil(caches.open('offline-cache-master'));
                                 });
                                 self.addEventListener('activate', e => e.waitUntil(self.clients.claim()));
                                 self.addEventListener('fetch', e => {
                                   if (e.request.mode === 'navigate')
                                     e.respondWith(new Response('<html><body>the old app</body></html>', { headers: { 'content-type': 'text/html' } }));
                                 });
                                 """;
        var profile = Directory.CreateTempSubdirectory("old-worker-").FullName;
        try
        {
            await using (var before = await fixture.OpenProfileAsync(profile))
            {
                await before.RouteAsync("**/service-worker.js", route => route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 200, ContentType = "application/javascript", Body = oldWorker
                }));
                var installing = before.Pages.Count > 0 ? before.Pages[0] : await before.NewPageAsync();
                await installing.GotoAsync(link);
                await installing.EvaluateAsync(
                    "async () => { await navigator.serviceWorker.register('/service-worker.js'); await navigator.serviceWorker.ready; }");
                await installing.GotoAsync(link);
                await Assertions.Expect(installing.GetByText("the old app")).ToBeVisibleAsync();
            }

            // The deploy: the same browser opened again, and the worker's script is the new one.
            await using var after = await fixture.OpenProfileAsync(profile);
            var page = after.Pages.Count > 0 ? after.Pages[0] : await after.NewPageAsync();
            await page.GotoAsync(link, new PageGotoOptions { WaitUntil = WaitUntilState.Commit });

            await Assertions.Expect(page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Create a passkey" }))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
        }
        finally
        {
            Directory.Delete(profile, recursive: true);
        }
    }

    // Sending a page on is a reload to whoever is on it: pressed just before, "Sign in with a passkey" lost its
    // prompt to the worker the front page had only begun to install. A browser's first worker replaces none,
    // and one of today's kind left the accounts pages to their service, so neither has a page to send on. The
    // worker's own script is run, with stand-ins for what a browser gives it.
    [SkippableFact]
    public async Task ANewWorker_SendsAnAccountsPageOn_OnlyWhereTheOneItReplacesAnsweredThem()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        // Its own address, as a document: an accounts page's policy runs no script handed over as text.
        await page.GotoAsync(new Uri(new Uri(fixture.WebChatUrl), "/service-worker.js").ToString());

        var sentOn = await page.EvaluateAsync<int[]>(
            """
            async () => {
              const script = await (await fetch(location.href)).text();
              const kept = new Set();
              const run = async version => {
                const handlers = {}, sent = [];
                const caches = {
                  open: async name => { kept.add(name); return { addAll: async () => {} }; },
                  keys: async () => [...kept], delete: async name => kept.delete(name)
                };
                const signIn = { url: `${location.origin}/accounts/sign-in`, navigate: async url => { sent.push(url); } };
                const self = {
                  importScripts: () => {}, assetsManifest: { version, assets: [] }, skipWaiting: () => {},
                  addEventListener: (type, handler) => { handlers[type] = handler; },
                  clients: { claim: async () => {}, matchAll: async () => [signIn] }
                };
                new Function('self', 'caches', 'setTimeout', script)(self, caches, done => queueMicrotask(done));
                for (const type of ['install', 'activate']) {
                  const waits = [];
                  handlers[type]({ waitUntil: promise => waits.push(promise) });
                  await Promise.all(waits);
                }
                // Every stand-in answers at once, so all of it is done by the browser's next turn.
                await new Promise(done => setTimeout(done));
                return sent.length;
              };
              const first = await run('one'), next = await run('two');
              kept.clear();
              kept.add('offline-cache-master');
              return [first, next, await run('three')];
            }
            """);

        sentOn.ShouldBe([0, 0, 1]);
    }

    // One browser through sign-in and out to the deployment's other pages, with the service worker an
    // installed app has. The proxy sends a page with no session to sign in, and sign-in brings it back to
    // where it was going, as the account whose passkey answered: a real ceremony, against Chromium's
    // virtual authenticator, through the stack's own Caddy and accounts service.
    //
    // Leaving the app by a full load (the agent's login link, the account page) and coming back in the
    // same window opens the conversation that was on screen, where the agent's reply arrives. An
    // installed app has no address bar to say which, and it came back to the list. And it has no address
    // bar to reach the person's own account by either: the avatar opens it, and its Back returns.
    //
    // A link in a message to a page another service serves on this host (the agent's login link, the
    // logins page) is opened as that page by a full load, never routed inside the app, which in an
    // installed app would leave the person on the chat with the login never opened. What tells a load from the
    // app's own routing is that the page is asked for; the answer here is nothing to show, which leaves the
    // window as it is.
    //
    // A device signed out from another one (a lost phone, say, signed out from the laptop's account page)
    // stops being the person at once, not when it next tries to send: until it was told, its open chat stayed
    // connected, was pushed the person's new private conversations and could open them.
    [SkippableFact]
    public async Task ASignedOutBrowser_SignsInAsThemselves_ComesBackFromTheirAccountToTheirConversation_LoadsAnotherServicesPageALinkLeadsTo_AndSignedOutFromAnotherDeviceLeavesTheChat()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var name = $"Passkey-{tag}";
        var (_, created) = await fixture.AccountsAsync("create-user", "--name", name, "--webchat");
        var userId = Regex.Match(created, "user (?<id>[0-9a-f]+),").Groups["id"].Value;
        var (_, minted) = await fixture.AccountsAsync("mint-link", "--user", userId);
        var link = minted.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith("http", StringComparison.Ordinal));

        var page = await fixture.CreatePageAsync(withServiceWorker: true);
        await AddVirtualAuthenticatorAsync(page);

        // Enrolling lands the browser on the deployment's front page, signed in.
        await page.GotoAsync(link);
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Create a passkey" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(fixture.DefaultSpaceUrl, _arrives);

        // The front page installs the app's service worker, which answers navigations from its
        // cache: it is what an installed app is, and it must still let sign-in through.
        await page.WaitForFunctionAsync(
            "() => !!navigator.serviceWorker.controller", null, new PageWaitForFunctionOptions { Timeout = 60_000 });
        await page.Context.ClearCookiesAsync();

        await page.GotoAsync(fixture.WebChatUrl);
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/accounts/sign-in"), _arrives);
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Sign in with a passkey" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(fixture.WebChatUrl, _arrives);

        await Assertions.Expect(page.Locator(".signed-in-person"))
            .ToHaveAttributeAsync("title", name, new LocatorAssertionsToHaveAttributeOptions { Timeout = 60_000 });
        await Assertions.Expect(page.Locator("textarea.chat-input"))
            .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 60_000 });

        await SelectAgentAsync(page);
        await page.Locator("textarea.chat-input").FillAsync($"Errand {tag}: answer only OK.");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Send", Exact = true })
            .ClickAsync(new LocatorClickOptions { Timeout = 30_000 });
        var open = page.Locator(".topic-item.selected", new PageLocatorOptions { HasText = $"Errand {tag}" });
        await Assertions.Expect(open).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        await page.Locator("button.signed-in-person").ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/accounts/account"), _arrives);
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Sign out", Exact = true }))
            .ToBeVisibleAsync();
        await page.Locator("a[data-back]").ClickAsync();

        await Assertions.Expect(open).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        await Assertions.Expect(page.Locator(".chat-message.user", new PageLocatorOptions { HasText = $"Errand {tag}" }))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        // As ChatMarkdown draws a message's link: a plain anchor, no target.
        await page.EvaluateAsync(
            """
            () => {
              const link = document.createElement('a');
              link.href = '/browse/0123456789abcdef0123456789abcdef/handoff/a-spent-link';
              link.textContent = 'a link in a message';
              link.id = 'message-link';
              document.querySelector('.messages-area, main, body').append(link);
            }
            """);
        // The worker asks for it on the page's behalf, so it is the context that is asked, not the page.
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.Context.RouteAsync("**/browse/**", async route =>
        {
            asked.TrySetResult();
            await route.FulfillAsync(new RouteFulfillOptions { Status = 204 });
        });

        // A sibling's approval overlay can cover the page at any moment (testing.md, "E2E Tests").
        await ClickThroughApprovalsAsync(page, page.Locator("#message-link"));

        // Routed as one of the app's own, the path would have been asked of nobody.
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await Assertions.Expect(open).ToHaveCountAsync(1);

        // Two devices at once: the laptop is a context of the test's own beside this one. The other sessions
        // are this browser's two, of its enrolment and of its sign-in.
        await using var laptopContext = await fixture.ContextOfAsync(
            page, (await fixture.AccountsAsync("mint-session", "--user", userId)).Output.Trim());
        var laptop = await laptopContext.NewPageAsync();
        await Assertions.Expect(page.GetByText("Connected", new PageGetByTextOptions { Exact = true }))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
        await laptop.GotoAsync(new Uri(new Uri(fixture.WebChatUrl), "/accounts/account").ToString());
        var otherDevices = laptop.Locator("li[data-session-id]").Filter(new LocatorFilterOptions { HasNot = laptop.Locator(".this-device") });
        foreach (var left in new[] { 2, 1 })
        {
            await Assertions.Expect(otherDevices).ToHaveCountAsync(left, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
            await otherDevices.First.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Sign out this device" }).ClickAsync();
        }

        await Assertions.Expect(laptop.Locator("li[data-session-id]")).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/accounts/sign-in"), _arrives);
    }

    // A platform authenticator that keeps discoverable credentials and verifies its user, standing
    // in for the phone's; it belongs to the page, so enrolling and signing in share one.
    private static async Task AddVirtualAuthenticatorAsync(IPage page)
    {
        var cdp = await page.Context.NewCDPSessionAsync(page);
        await cdp.SendAsync("WebAuthn.enable");
        await cdp.SendAsync("WebAuthn.addVirtualAuthenticator", new Dictionary<string, object>
        {
            ["options"] = new
            {
                protocol = "ctap2",
                transport = "internal",
                hasResidentKey = true,
                hasUserVerification = true,
                isUserVerified = true
            }
        });
    }
}