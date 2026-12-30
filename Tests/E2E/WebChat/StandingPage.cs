using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The pages a collection's tests hand on to each other while they pass. Booting the app is three seconds of a
// core and, in a full run, several of the clock, and most cases want no more of it than a conversation of
// their own: a test here is given a signed-in page of the size it asks for, on a new conversation of the
// agent the page opened on, with nothing written in its composer. A test about two people takes two of them.
//
// Its person is the page's, so the list holds the conversations of the tests before it: a row is found by
// the test's own tag, and nothing may count them. A test that needs the page's own boot, a person nobody
// else was or a role no member has asks the fixture for a page of its own instead.
//
// A failed test hands on nothing. Neither does one that left the device remembering a model, an effort, a
// filter or a look it did not have, or the composer saying why a dictation came to nothing, which stands
// until another begins: both are seen here. A page patched beyond what is put back below only the test
// knows of, and says (spoilsIt).
internal static class StandingPage
{
    private static readonly (int Width, int Height) _desktop = (1280, 720);

    internal static Task RunAsync(
        WebChatE2EFixture fixture, Func<IPage, Task> test, (int Width, int Height)? size = null,
        bool hasTouch = false, bool isMobile = false, bool spoilsIt = false) =>
        RunAsync(fixture, (page, _) => test(page), size, hasTouch, isMobile, spoilsIt);

    // Two members of the household, each on a page of their own.
    internal static Task RunForTwoAsync(WebChatE2EFixture fixture, Func<IPage, IPage, Task> test) =>
        RunAsync(fixture, one => RunAsync(fixture, other => test(one, other)));

    // The conversation as the page's person reads it on their other device: from what the hub kept, which is
    // all a page that never held it has, as one loaded again reads it. That device's page stands by as this one
    // does, so it costs no app start past the lane's first, and a test that asks for it asks once a
    // conversation: opened there, it is held there too. What only a load does (the screen painted before the
    // app, the conversation opened by itself) is WebChatLastVisitE2ETests'.
    internal static async Task<IPage> OnTheirOtherDeviceAsync(WebChatE2EFixture fixture, IPage page, string topic)
    {
        var other = await TheirOtherDeviceAsync(fixture, page);
        await QueueE2E.OpenTopicPastTheOverlayAsync(other, topic);
        await QueueE2E.UserMessage(other, topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        return other;
    }

    // That device as its last test left it, on the agent this page is on: none of this test's conversations is
    // opened there.
    internal static async Task<IPage> TheirOtherDeviceAsync(WebChatE2EFixture fixture, IPage page)
    {
        var other = await fixture.OtherDeviceStandingByAsync(page);
        await other.SetViewportSizeAsync(page.ViewportSize!.Width, page.ViewportSize.Height);
        if (other.Url == "about:blank")
        {
            await GotoWebChatAsync(other, fixture.WebChatUrl);
            await AppOnScreenAsync(other);
        }

        await PickAgentAsync(other, await AgentAsync(page));
        return other;
    }

    // The test is told whose page it is, by the name the household knows them under.
    internal static async Task RunAsync(
        WebChatE2EFixture fixture, Func<IPage, string, Task> test, (int Width, int Height)? size = null,
        bool hasTouch = false, bool isMobile = false, bool spoilsIt = false)
    {
        var (width, height) = size ?? _desktop;
        var kind = new WebChatE2EFixture.PageKind(hasTouch, isMobile);
        var stood = fixture.TakeStandingPage(kind);
        var standing = stood ?? await fixture.CreateStandingPageAsync(kind);
        var page = standing.Page;
        var handedOn = false;
        try
        {
            if (!isMobile)
            {
                await page.SetViewportSizeAsync(width, height);
            }

            if (stood is null)
            {
                await GotoWebChatAsync(page, fixture.WebChatUrl);
                await SelectAgentAsync(page);
                standing.AgentId = await AgentAsync(page);
            }
            else
            {
                await StartAfreshAsync(page, standing.AgentId);
            }

            var left = await LeftOnItAsync(page);
            try
            {
                await test(page, standing.Person);
            }
            finally
            {
                if (!page.IsClosed)
                {
                    await DrainPendingApprovalsAsync(page);
                }
            }

            foreach (var beside in page.Context.Pages.Where(other => other != page))
            {
                await beside.CloseAsync();
            }

            handedOn = !spoilsIt && !page.IsClosed && await LeftOnItAsync(page) == left;
        }
        finally
        {
            if (handedOn)
            {
                fixture.KeepStandingPage(standing);
            }
            else
            {
                await fixture.CloseStandingPageAsync(standing);
            }
        }
    }

    private static async Task StartAfreshAsync(IPage page, string? agentId)
    {
        await page.UnrouteAllAsync();

        // A microphone and a wake lock are patched over the browser's own, which are then back under them. The
        // page has no style element of its own: what is there is a test's (AddStyleTagAsync).
        await page.EvaluateAsync(
            """
            () => {
                delete navigator.mediaDevices.getUserMedia;
                delete navigator.wakeLock;
                document.querySelectorAll('style').forEach(added => added.remove());
            }
            """);
        await DismissApprovalOverlayAsync(page);
        await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
        await Assertions.Expect(page.Locator("#app .chat-message, #app .turn-activity")).ToHaveCountAsync(0);

        await PickAgentAsync(page, agentId);

        var composer = page.Locator("textarea.chat-input");
        await Assertions.Expect(composer).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 60_000 });
        await composer.FillAsync("");
    }

    internal static async Task PickAgentAsync(IPage page, string? agentId)
    {
        if (await AgentAsync(page) == agentId)
        {
            return;
        }

        // Dispatched: on a phone the agents are in a sheet that is closed.
        var agent = page.Locator($".agent-seg[data-agent-id='{agentId}']");
        await agent.DispatchEventAsync("click");
        await Assertions.Expect(agent).ToHaveClassAsync(new Regex(@"\bon\b"));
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