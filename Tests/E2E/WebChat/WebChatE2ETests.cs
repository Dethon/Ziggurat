using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs.WebChat;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

[Collection(WebChatE2ECollections.Chat)]
[Trait("Category", "E2E")]
public class WebChatE2ETests(WebChatE2EFixture fixture)
{
    // DOMContentLoaded rather than NetworkIdle. Every case here goes on to wait for something the
    // app can only show once it has booted and connected — the composer being enabled, a row, the
    // microphone — so waiting for the network to fall quiet first buys nothing and costs its own
    // half-second idle window plus the tail of the WASM payload, on every page the suite opens.
    // The dashboard's pages deliberately keep NetworkIdle: they read counts straight off the
    // document with no locator to wait on.
    internal static Task GotoWebChatAsync(IPage page, string url) =>
        page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

    // A page loaded again paints its last screen before the app is up: a picture, in which every
    // selector of the app's matches something that is not the app. The app is on screen once it has
    // mounted, after which nothing is painted, and the picture is gone.
    internal static async Task AppOnScreenAsync(IPage page)
    {
        await PageHistory.ExplainingAsync(page, () => E2ETrace.TimeAsync("page:app-mounted", () =>
            Assertions.Expect(page.Locator("#app .main-layout"))
                .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 })));
        await Assertions.Expect(page.Locator("#last-screen"))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }

    // A conversation's page loaded again, read only once it is the app that is on screen: a page at
    // rest has kept its screen, so every reload paints one.
    internal static async Task ReloadWebChatAsync(IPage page)
    {
        await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await AppOnScreenAsync(page);
    }

    // Read at once and not waited for: a target gone in between has nothing to say.
    private static async Task<string?> ExpandedAsync(ILocator target)
    {
        try
        {
            return await target.GetAttributeAsync("aria-expanded", new LocatorGetAttributeOptions { Timeout = 1_000 });
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            return null;
        }
    }

    // The page is signed in before it opens (WebChatE2EFixture.CreateSignedInPageAsync), so there is
    // nobody to pick: what is left is the agent and a fresh topic.
    // What is written in the composer, sent the way every device can send it: Enter sends only
    // where a keyboard has Shift for a new line, and on a touch page it is the new line. Dispatched
    // rather than pressed, as Enter was: a sibling's approval overlay may cover the button, and the
    // send is not what these cases are about.
    //
    // Waited for first: the button is disabled until the app has taken in what was written, and a
    // click dispatched at a disabled button goes nowhere and says nothing.
    internal static async Task SendAsync(ILocator composer)
    {
        var send = composer.Page.Locator("[data-testid=composer-send]");
        await Assertions.Expect(send).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 30_000 });
        await send.DispatchEventAsync("click");
    }

    internal static async Task SelectAgentAsync(IPage page)
    {
        // Dismiss any approval-modal-overlay left by the StreamResumeService.
        // When a new page connects, the server may push pending approval state from
        // a previous test's session, showing the overlay and blocking all clicks.
        await AppOnScreenAsync(page);
        await DismissApprovalOverlayAsync(page);

        var chatInput = page.Locator("textarea.chat-input");

        // The chat input becomes enabled once the app has booted, SignalR is connected and an
        // agent is selected. The boot is in this wait too, which in a full-suite run is the
        // container serving every other test at the same time, so it is given what the boot and
        // the connect used to be given apiece.
        await PageHistory.ExplainingAsync(page, () => E2ETrace.TimeAsync("page:composer-enabled", () =>
            Assertions.Expect(chatInput).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 60_000 })));

        // Start a fresh topic so previous test messages don't pollute context. Through approvals: a sibling's
        // overlay can arrive at any point. And for a minute, as every click: twice five seconds was once in a
        // loaded run too short for the button to be found stable at all.
        var newTopicBtn = page.Locator(".hearth-new:visible");
        if (await newTopicBtn.IsVisibleAsync())
        {
            await ClickThroughApprovalsAsync(page, newTopicBtn);
        }
    }

    internal static Task DismissApprovalOverlayAsync(IPage page) =>
        RejectEveryVisibleApprovalAsync(page, TimeSpan.FromSeconds(15));

    // The one guard for any single click a leaked approval overlay can intercept: dismiss
    // whatever is showing, click, and on interception dismiss and try again. The overlay rides
    // a fire-and-forget resume chain, so it can arrive between the dismissal and the click.
    // Tried for a minute in all, not three times: a page still booting beside a second suite was
    // not ready for its click within three tries' fifteen seconds.
    //
    // A click is acknowledged once the page has run what it set off, so on a busy machine one can land
    // and still outlast its five seconds; when what it set off took the target away (Send hides once the
    // composer is empty, a conversation's name turns into its editor), trying again waited out the minute
    // for a control that was never coming back. A target there before the click and gone after it is a
    // click that landed: the caller's next assertion is what checks it did what it was for.
    //
    // So is a target that stays and says it opened or closed something (aria-expanded): a menu's button
    // lies under the menu's backdrop once it is open, which took every further click for the minute.
    internal static async Task ClickThroughApprovalsAsync(IPage page, ILocator target, int clickTimeoutMs = 5_000)
    {
        var giveUp = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (true)
        {
            await DismissApprovalOverlayAsync(page);
            var shown = await target.IsVisibleAsync();
            var expanded = shown ? await ExpandedAsync(target) : null;
            try
            {
                await target.ClickAsync(new LocatorClickOptions { Timeout = clickTimeoutMs });
                return;
            }
            catch (TimeoutException failure)
            {
                if (shown && (!await target.IsVisibleAsync() || await ExpandedAsync(target) != expanded))
                {
                    return;
                }

                if (DateTime.UtcNow >= giveUp)
                {
                    throw new TimeoutException($"{failure.Message}\n--- the page after a minute ---\n{await PageStateAsync(page)}", failure);
                }
            }
        }
    }

    // What a page that would not take a click was showing: a minute of a control missing or covered is a
    // page in some state, and the state is what the next sighting needs, not the locator's call log.
    internal static async Task<string> PageStateAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string>(
                """
                () => JSON.stringify({
                    url: location.pathname,
                    connection: document.querySelector('.connection-status')?.textContent?.trim() ?? null,
                    composer: document.querySelector('textarea.chat-input')
                        ? { disabled: document.querySelector('textarea.chat-input').disabled, value: document.querySelector('textarea.chat-input').value }
                        : null,
                    selected: document.querySelector('.topic-item.selected .topic-name')?.textContent ?? null,
                    header: document.querySelector('.header-conversation-name')?.textContent ?? null,
                    sheet: document.querySelector('.hearth')?.className ?? null,
                    overlays: [...document.querySelectorAll('.approval-modal-overlay, .modal-overlay, .toast-message')].map(e => e.className + ': ' + e.textContent.trim().slice(0, 80)),
                    rows: document.querySelectorAll('.topic-item').length
                })
                """);
        }
        catch (PlaywrightException ex)
        {
            return $"(unread: {ex.Message})";
        }
    }

    // Rows are ordered by LastMessageAt desc and re-render while replies stream, so they reorder
    // between an elementFromPoint aim and the tap that follows — the tap then lands on whichever
    // conversation slid under the coordinate. Wait until the order stops moving before aiming at
    // anything by coordinate, and keep rejecting approval prompts, because .approval-modal-overlay
    // (z-index 1000) covers the whole viewport and swallows the gesture.
    //
    // The rule is unchanged — two readings a second apart that agree, with none of the caller's own
    // replies still streaming — but the wait now falls between them rather than before the first, so
    // a caller whose replies landed long ago is told so on its first look instead of after a second
    // of sleeping. Requiring more than one agreeing pair was tried and reverted: rows that reorder
    // while two replies stream rarely agree twice running, and the case that used to settle in five
    // seconds spent the whole cap.
    //
    // The caller's tag is what says which rows are its own; RowSettle holds why the question is
    // narrowed to them. Waiting on every row in the space instead was the suite's single largest
    // source of wall-clock variance: one sibling's reply that never completes leaves a row pulsing,
    // and every later wait in that space then spent its whole cap before passing anyway.
    internal static Task<string> WaitForRowsToStopMovingAsync(
        IPage page, string tag, [CallerMemberName] string caller = "") =>
        E2ETrace.TimeAsync($"rows-settle:{caller}", () => WaitForRowsToStopMovingCoreAsync(page, tag));

    // Long enough to cover a reply that has to be waited out, short enough that a wait which cannot
    // be satisfied is a cost the run can absorb. Settling is normally under ten seconds.
    private static readonly TimeSpan _rowsSettleCap = TimeSpan.FromSeconds(30);

    internal static async Task<string> WaitForRowsToStopMovingCoreAsync(IPage page, string tag)
    {
        var deadline = DateTime.UtcNow + _rowsSettleCap;
        var previous = "";
        while (DateTime.UtcNow < deadline)
        {
            await DismissApprovalOverlayAsync(page);
            var snapshot = await page.EvaluateAsync<string>(
                """
                () => [...document.querySelectorAll('.topic-item')]
                    .map(r => (r.classList.contains('is-streaming') ? '*' : '')
                        + r.querySelector('.topic-name').textContent.trim()).join('|')
                """);
            if (RowSettle.HasSettled(previous, snapshot, tag))
            {
                return snapshot;
            }

            previous = snapshot;
            await page.WaitForTimeoutAsync(1_000);
        }

        return $"{previous} (STILL MOVING at {_rowsSettleCap.TotalSeconds:0}s cap)";
    }

    // The prompt on screen is the oldest request still waiting (ApprovalState.Pending is a
    // queue), so answering one surfaces the next in the same instant and the overlay never
    // hides in between. Rejecting once and expecting a clear screen fails whenever the agent
    // has more than one request outstanding — reject until nothing is left instead.
    //
    // This is cleanup, not an assertion: at the deadline it gives up quietly and leaves the
    // caller's own step to report what a stuck overlay broke.
    internal static async Task RejectEveryVisibleApprovalAsync(IPage page, TimeSpan budget)
    {
        var overlay = page.Locator(".approval-modal-overlay");
        var rejectBtn = page.Locator(".btn-reject");
        // Somebody else's question, shown to a page that sees all the household's topics: the card
        // offers no answer, only Close, which clears this page and answers nothing.
        var closeBtn = page.Locator(".btn-close-approval");

        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline && await overlay.IsVisibleAsync())
        {
            var showing = await CurrentApprovalIdAsync(page);
            if (showing is null)
            {
                // The prompt went away while this was asking, which is the goal, or its overlay is up
                // ahead of it: the look at the overlay above says which.
                await page.WaitForTimeoutAsync(50);
                continue;
            }

            if (!await rejectBtn.IsVisibleAsync() && await closeBtn.IsVisibleAsync())
            {
                try
                {
                    await closeBtn.ClickAsync(new LocatorClickOptions { Timeout = 5_000 });
                }
                catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
                {
                    // Replaced or cleared from under the click; read what is showing now.
                }

                continue;
            }

            if (!await rejectBtn.IsVisibleAsync())
            {
                // An overlay is up and carries an id, but is not answerable yet: the modal is
                // mid-render, or its buttons are still disabled while a previous answer is in
                // flight. Returning here left the caller with a covered viewport and called it
                // dismissed, which is how a leaked overlay survived to fail an assertion that had
                // already checked for one. It is a moment in the overlay's life, not a state to
                // give up on, so look again — the deadline above is what bounds this.
                await page.WaitForTimeoutAsync(100);
                continue;
            }

            if (!await AnswerableAsync(page, showing))
            {
                continue;
            }

            try
            {
                await rejectBtn.ClickAsync(new LocatorClickOptions { Timeout = 5_000 });
            }
            catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
            {
                // The modal this click aimed at was replaced by the next request's, or answered
                // from under it: the button goes unstable and then detaches, and Playwright's own
                // retries run out against a target that is no longer the one on screen. That is a
                // change of state and not a failure to dismiss, so re-read what is showing now and
                // answer that instead — the deadline is what bounds this, not one click's patience.
                continue;
            }

            await WaitUntilApprovalAnsweredAsync(page, showing, TimeSpan.FromSeconds(10));
        }
    }

    // The id of the request the modal is showing, or null when nothing is on screen — including
    // the case where the prompt goes away while this is asking. Read at once, not waited for.
    internal static Task<string?> CurrentApprovalIdAsync(IPage page) =>
        page.EvaluateAsync<string?>("() => document.querySelector('.approval-modal')?.dataset.approvalId ?? null");

    // Whether this request's prompt takes an answer, told once it does or is gone. Its buttons stay disabled
    // while an answer is in flight, and that answer takes the modal away: a click made straight after another
    // answer waited out its five seconds for a button that was never coming back.
    private static async Task<bool> AnswerableAsync(IPage page, string approvalId)
    {
        try
        {
            var state = await page.WaitForFunctionAsync(
                """
                id => {
                    const modal = document.querySelector('.approval-modal');
                    if (modal?.dataset.approvalId !== id) return 'gone';
                    return modal.querySelector('.btn-reject')?.disabled === false && 'answerable';
                }
                """,
                approvalId, new PageWaitForFunctionOptions { Timeout = 5_000 });
            return await state.JsonValueAsync<string>() == "answerable";
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // Answered means this request is off the screen — either nothing is prompting any more, or
    // the next request in the queue has taken its place. Waiting for "no modal" instead would
    // fail whenever another request was already waiting behind this one.
    internal static async Task WaitUntilApprovalAnsweredAsync(IPage page, string approvalId, TimeSpan budget)
    {
        var answered = page.Locator($".approval-modal[data-approval-id='{approvalId}']");
        await Assertions.Expect(answered).ToBeHiddenAsync(
            new LocatorAssertionsToBeHiddenOptions { Timeout = (float)budget.TotalMilliseconds });
    }

    // Drives the conversation to a fully quiesced state before the test exits.
    //
    // Pending approvals live in ApprovalService._pendingApprovals — an in-memory,
    // per-container dictionary keyed by topic that survives across pages for the whole
    // suite run. It is cleared ONLY by an explicit approve/reject (RespondToApprovalAsync)
    // or DeleteTopic; the Cancel button (ChatHub.CancelTopic) does NOT clear it. If a test
    // exits while the agent has issued a (possibly follow-up) request_approval, that entry
    // leaks and StreamResumeService re-raises the overlay on every later test's page.
    //
    // Rejecting calls RespondToApprovalAsync server-side, removing the entry. The agent may
    // then issue another tool call, and several requests can be waiting at once, so loop until
    // no overlay reappears and nothing is streaming instead of relying on the next test to
    // dismiss a stale overlay.
    internal static async Task DrainPendingApprovalsAsync(IPage page)
    {
        var overlay = page.Locator(".approval-modal-overlay");
        var cancelButton = page.Locator("[data-testid=composer-cancel]");

        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (await overlay.IsVisibleAsync())
            {
                try
                {
                    await RejectEveryVisibleApprovalAsync(page, TimeSpan.FromSeconds(20));
                }
                catch (Exception e) when (e is TimeoutException or PlaywrightException)
                {
                    // A reject that will not click leaves the entry for the next test's
                    // dismissal to clear. This runs in a finally, so it must never replace the
                    // failure the test itself is reporting. A click timeout surfaces as
                    // TimeoutException, but the Expect assertion inside
                    // WaitUntilApprovalAnsweredAsync throws PlaywrightException on ITS timeout,
                    // so both are given up on quietly.
                    return;
                }

                continue;
            }

            // No modal. While the stream is still active the agent may still emit another
            // approval, so keep polling. Once nothing is streaming and no modal reappears
            // within a stable window, the conversation is quiesced server-side.
            if (await cancelButton.IsVisibleAsync())
            {
                await page.WaitForTimeoutAsync(100);
                continue;
            }

            // A message queued behind the turn starts its own as this one ends. The window is the suite's
            // settle, not seconds: an approval is offered to its own person's pages, and each test has a
            // person of its own, so one missed here reaches no other test.
            await Eventually.Settle();
            if (!await overlay.IsVisibleAsync() && !await cancelButton.IsVisibleAsync())
            {
                return;
            }
        }
    }

    // A space is its household's configuration: its name and colour on the page and in the manifest an
    // install reads (its title bar a shade of the colour, which the icon drawn in it stands out from), and the agent it opens on when the person picked none there. Its picker is the
    // household's agents, in its configuration's order and under the names it gives them.
    //
    // An installed app's browser reads the manifest a launch links, as early as the page's first, and
    // swaps the app's icon and name for whatever it says: a default-coloured one linked before the hub
    // had named the space turned the space's installed app into the default space's. A page that has
    // heard from the hub once links the space's own from the start and never another on the way.
    [SkippableFact]
    public async Task ASpace_OpensWithItsHouseholdsNameColourAndAgent_AndOpenedAgainLinksOnlyItsOwnManifestFromTheFirst()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var kitchen = WebChatStack.Kitchen;
        const string accentApplied =
            "color => getComputedStyle(document.documentElement).getPropertyValue('--space-accent').trim() === color";

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex(), withServiceWorker: true);
        await GotoWebChatAsync(page, fixture.DefaultSpaceUrl + kitchen.Slug);

        await Assertions.Expect(page.Locator(".agent-seg.on:visible").First)
            .ToContainTextAsync("Vision Agent", new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
        await Assertions.Expect(page).ToHaveTitleAsync(new Regex($"{kitchen.Name}$"));
        await page.WaitForFunctionAsync(accentApplied, kitchen.AccentColor);
        var manifestHref = await page.Locator("link[rel=manifest]").GetAttributeAsync("href");
        var manifest = await page.APIRequest.GetAsync(new Uri(new Uri(fixture.WebChatUrl), manifestHref).ToString());
        var installed = JsonNode.Parse(await manifest.TextAsync())!.AsObject();
        installed["short_name"]!.GetValue<string>().ShouldBe(kitchen.Name);
        installed["start_url"]!.GetValue<string>().ShouldBe($"/{kitchen.Slug}");
        installed["theme_color"]!.GetValue<string>().ShouldBe(SpaceIcon.BarColor(kitchen.AccentColor));
        await Assertions.Expect(page.Locator(".agent-seg:visible .agent-seg-name"))
            .ToHaveTextAsync([.. WebChatStack.Agents.Agents.Select(agent => agent.Definition!.Name)]);

        await page.AddInitScriptAsync("""
            window.__manifestHrefs = [];
            document.addEventListener('DOMContentLoaded', () => {
                const link = document.querySelector('link[rel=manifest]');
                window.__manifestHrefs.push(link.getAttribute('href'));
                new MutationObserver(() => window.__manifestHrefs.push(link.getAttribute('href')))
                    .observe(link, { attributes: true, attributeFilter: ['href'] });
            });
            """);
        await page.ReloadAsync();
        // A boot like the first, said why when it does not come: it once stayed away a whole wait
        // under the full suite and left nothing to read, and was not seen again in ninety tries.
        await PageHistory.ExplainingAsync(page, () => page.WaitForFunctionAsync(accentApplied, kitchen.AccentColor));
        await page.WaitForFunctionAsync("name => document.title.endsWith(name)", kitchen.Name);

        var hrefs = await page.EvaluateAsync<string[]>("() => window.__manifestHrefs");
        hrefs.ShouldNotBeEmpty();
        foreach (var href in hrefs)
        {
            var linked = JsonNode.Parse(await (await page.APIRequest.GetAsync(new Uri(new Uri(fixture.WebChatUrl), href).ToString())).TextAsync())!.AsObject();
            linked["short_name"]!.GetValue<string>().ShouldBe(kitchen.Name, href);
            linked["theme_color"]!.GetValue<string>().ShouldBe(SpaceIcon.BarColor(kitchen.AccentColor), href);
            linked["icons"]![0]!["src"]!.GetValue<string>()
                .ShouldBe($"/icon.svg?color={Uri.EscapeDataString(kitchen.AccentColor)}", href);
        }
    }

    // The orbit is everyone's mark. Holding it swaps it for the cat on this device alone: on the page,
    // in the tab and in the manifest an install reads, none of which the menu's press may open. Her
    // badge carries the space's colour, the orbit being drawn in it. A page loaded again links the
    // cat's manifest from the first, for the same reason a space's is (the test above).
    [SkippableFact]
    public async Task HoldingTheMark_SwapsItForTheCatOnThisDevice_OnThePageTheTabAndTheManifestFromTheFirst()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var kitchen = WebChatStack.Kitchen;
        var orbit = SpaceIcon.Url(kitchen.AccentColor);
        var cat = SpaceIcon.Url(kitchen.AccentColor, SpaceMark.Cat);

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.DefaultSpaceUrl + kitchen.Slug);
        await AppOnScreenAsync(page);
        var mark = page.Locator(".header-logo");
        await Assertions.Expect(mark).ToHaveAttributeAsync("src", orbit, new LocatorAssertionsToHaveAttributeOptions { Timeout = 60_000 });

        var menu = page.Locator(".space-switcher-toggle");
        await Assertions.Expect(menu).ToHaveCountAsync(1);

        await HoldUntilAsync(page, mark, cat);
        await page.Mouse.UpAsync();

        await Assertions.Expect(page.Locator(".space-switcher.open")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("link[rel=icon]"))
            .ToHaveAttributeAsync("href", SpaceIcon.TabUrl(kitchen.AccentColor, SpaceMark.Cat));
        var manifestHref = await page.Locator("link[rel=manifest]").GetAttributeAsync("href");
        (await IconOfAsync(page, manifestHref!)).ShouldBe(cat);
        (await TextOfAsync(page, cat)).ShouldBe(SpaceIcon.Svg(kitchen.AccentColor, SpaceMark.Cat));
        (await TextOfAsync(page, SpaceIcon.TabUrl(kitchen.AccentColor)))
            .ShouldBe(SpaceIcon.Tab(kitchen.AccentColor));

        await page.AddInitScriptAsync("""
            window.__manifestHrefs = [];
            document.addEventListener('DOMContentLoaded', () => {
                const link = document.querySelector('link[rel=manifest]');
                window.__manifestHrefs.push(link.getAttribute('href'));
                new MutationObserver(() => window.__manifestHrefs.push(link.getAttribute('href')))
                    .observe(link, { attributes: true, attributeFilter: ['href'] });
            });
            """);
        await page.ReloadAsync();
        await AppOnScreenAsync(page);
        await Assertions.Expect(mark).ToHaveAttributeAsync("src", cat, new LocatorAssertionsToHaveAttributeOptions { Timeout = 60_000 });
        await page.WaitForFunctionAsync("name => document.title.endsWith(name)", kitchen.Name);
        var hrefs = await page.EvaluateAsync<string[]>("() => window.__manifestHrefs");
        hrefs.ShouldNotBeEmpty();
        foreach (var href in hrefs)
        {
            (await IconOfAsync(page, href)).ShouldBe(cat, href);
        }

        // A hold let go somewhere else ends in no press, and the next press is the menu's as ever.
        await HoldUntilAsync(page, mark, orbit);
        await page.Mouse.MoveAsync(600, 400);
        await page.Mouse.UpAsync();
        await menu.ClickAsync();

        await Assertions.Expect(page.Locator(".space-switcher.open")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("link[rel=icon]"))
            .ToHaveAttributeAsync("href", SpaceIcon.TabUrl(kitchen.AccentColor));
        (await IconOfAsync(page, (await page.Locator("link[rel=manifest]").GetAttributeAsync("href"))!)).ShouldBe(orbit);
    }

    // A phone holds with a finger: real touch input over CDP, which Chromium turns into the pointer
    // events and the long-press gesture a person's finger makes. The tap after it is the menu's.
    [SkippableFact]
    public async Task AFingerHoldingTheMark_SwapsItToo_AndTheNextTapOpensTheMenu()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var kitchen = WebChatStack.Kitchen;

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex(), isMobile: true);
        await GotoWebChatAsync(page, fixture.DefaultSpaceUrl + kitchen.Slug);
        await AppOnScreenAsync(page);
        var mark = page.Locator(".header-logo");
        await Assertions.Expect(mark).ToHaveAttributeAsync(
            "src", SpaceIcon.Url(kitchen.AccentColor), new LocatorAssertionsToHaveAttributeOptions { Timeout = 60_000 });
        // The mark is drawn again inside the menu's button once the hub has listed the person's places,
        // and its address is set before its picture has come: until both, there is nothing to aim at.
        await Assertions.Expect(page.Locator(".space-switcher-toggle")).ToHaveCountAsync(1);
        await Assertions.Expect(mark).ToBeVisibleAsync();
        var box = (await mark.BoundingBoxAsync()).ShouldNotBeNull();
        var (x, y) = (box.X + box.Width / 2, box.Y + box.Height / 2);
        var cdp = await page.Context.NewCDPSessionAsync(page);

        await TouchAsync(cdp, "touchStart", new Dictionary<string, object> { ["x"] = x, ["y"] = y, ["id"] = 1 });
        await Assertions.Expect(mark).ToHaveAttributeAsync("src", SpaceIcon.Url(kitchen.AccentColor, SpaceMark.Cat));
        await TouchAsync(cdp, "touchEnd");

        await Assertions.Expect(page.Locator(".space-switcher.open")).ToHaveCountAsync(0);
        await page.Touchscreen.TapAsync(x, y);
        await Assertions.Expect(page.Locator(".space-switcher.open")).ToHaveCountAsync(1);
    }

    private static Task TouchAsync(ICDPSession cdp, string type, params Dictionary<string, object>[] points) =>
        cdp.SendAsync("Input.dispatchTouchEvent", new Dictionary<string, object>
        {
            ["type"] = type,
            ["touchPoints"] = points
        });

    // Held, never pressed for a while: the button stays down until the mark has changed.
    private static async Task HoldUntilAsync(IPage page, ILocator mark, string src)
    {
        await mark.HoverAsync();
        await page.Mouse.DownAsync();
        await Assertions.Expect(mark).ToHaveAttributeAsync("src", src);
    }

    private async Task<string> TextOfAsync(IPage page, string path) =>
        await (await page.APIRequest.GetAsync(new Uri(new Uri(fixture.WebChatUrl!), path).ToString())).TextAsync();

    private async Task<string> IconOfAsync(IPage page, string manifestHref) =>
        JsonNode.Parse(await TextOfAsync(page, manifestHref))!["icons"]![0]!["src"]!.GetValue<string>();
}