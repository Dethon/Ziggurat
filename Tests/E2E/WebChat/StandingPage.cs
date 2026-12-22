using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The page a collection's tests hand on to each other while they pass. Booting the app is two seconds of a
// core and, in a full run, several of the clock, and most cases want no more of it than a conversation of
// their own: a test here is given a signed-in page of the size it asks for, on a new conversation of the
// agent the page opened on, with nothing written in its composer.
//
// Its person is the page's, so the list holds the conversations of the tests before it: a row is found by
// the test's own tag, and nothing may count them. A test that needs the page's own boot, a socket routed
// under it or a person nobody else was asks the fixture for a page of its own instead.
//
// A failed test hands on nothing. Neither does one that left the device remembering a model, an effort, a
// filter or a look it did not have, or the composer saying why a dictation came to nothing, which stands
// until another begins: both are seen here. A page patched beyond what is put back below only the test
// knows of, and says (spoilsIt).
internal static class StandingPage
{
    private static readonly (int Width, int Height) _desktop = (1280, 720);

    internal static async Task RunAsync(
        WebChatE2EFixture fixture, Func<IPage, Task> test, (int Width, int Height)? size = null,
        bool hasTouch = false, bool isMobile = false, bool spoilsIt = false)
    {
        var (width, height) = size ?? _desktop;
        var kind = $"{hasTouch}/{isMobile}";
        var stood = fixture.TakeStandingPage(kind);
        var page = stood?.Page ?? await fixture.CreateSignedInPageAsync(fixture.NextUserIndex(), hasTouch, isMobile);
        if (!isMobile)
        {
            await page.SetViewportSizeAsync(width, height);
        }

        if (stood is null)
        {
            await GotoWebChatAsync(page, fixture.WebChatUrl);
            await SelectAgentAsync(page);
        }
        else
        {
            await StartAfreshAsync(page, stood.AgentId);
        }

        stood ??= new WebChatE2EFixture.Standing(kind, page, await AgentAsync(page));

        var left = await LeftOnItAsync(page);
        try
        {
            await test(page);
        }
        finally
        {
            if (!page.IsClosed)
            {
                await DrainPendingApprovalsAsync(page);
            }
        }

        if (!spoilsIt && !page.IsClosed && await LeftOnItAsync(page) == left)
        {
            fixture.KeepStandingPage(stood);
        }
    }

    private static async Task StartAfreshAsync(IPage page, string? agentId)
    {
        await page.UnrouteAllAsync();

        // A microphone and a wake lock are patched over the browser's own, which are then back under them.
        await page.EvaluateAsync("() => { delete navigator.mediaDevices.getUserMedia; delete navigator.wakeLock; }");
        await DismissApprovalOverlayAsync(page);
        await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
        await Assertions.Expect(page.Locator("#app .chat-message, #app .turn-activity")).ToHaveCountAsync(0);

        if (await AgentAsync(page) != agentId)
        {
            // Dispatched: on a phone the agents are in a sheet that is closed.
            var agent = page.Locator($".agent-seg[data-agent-id='{agentId}']");
            await agent.DispatchEventAsync("click");
            await Assertions.Expect(agent).ToHaveClassAsync(new Regex(@"\bon\b"));
        }

        var composer = page.Locator("textarea.chat-input");
        await Assertions.Expect(composer).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 60_000 });
        await composer.FillAsync("");
    }

    private static Task<string?> AgentAsync(IPage page) =>
        page.EvaluateAsync<string?>("() => document.querySelector('.agent-seg.on')?.dataset.agentId ?? null");

    // What the device keeps of a person's choices but the agent, which is put back, and what the composer
    // says of the last dictation.
    private static Task<string> LeftOnItAsync(IPage page) =>
        page.EvaluateAsync<string>(
            """
            () => JSON.stringify([
                document.querySelector('.composer-refusal, .composer-hint')?.innerText,
                ...Object.entries(localStorage)
                    .filter(([key]) => /^(agentConfigPatch:|topicFilter$|theme$|mark$)/.test(key)).sort()
            ])
            """);
}