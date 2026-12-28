using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The rail beside a conversation: a strip per turn, the strips of the turns on screen lit, a press on one
// taking the reader to that turn's question, and a pill back to the end once they have scrolled away.
// In the list-scroll collection: one more short chain beside the sheet's scrolling case.
[Collection(WebChatE2ECollections.ListScroll)]
[Trait("Category", "E2E")]
public sealed class TurnRailE2ETests(WebChatE2EFixture fixture)
{
    // Then a reply streaming in grows the conversation under the reader: a jump away from the end is not
    // pulled back to it, and the pill follows the end again from where it lands.
    [SkippableFact]
    public async Task OnADesktop_TheRailJumpsToATurn_PreviewsIt_ThePillComesBackToTheEnd_AndWhileAReplyStreamsAJumpStaysWhereItLanded()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await StandingPage.RunAsync(fixture, async page =>
        {
            var words = await ThreeTurnsAsync(page);
            await TraceFollowingAsync(page);

            var track = page.Locator(".turn-rail-track");
            await Assertions.Expect(page.Locator(".turn-rail-mark")).ToHaveCountAsync(3);
            await Assertions.Expect(page.Locator(".scroll-to-end")).ToBeHiddenAsync();

            // A streamed chunk's render queues a snap to the end while the end is followed; a jump in that
            // same frame is still where the reader asked to go.
            await page.EvaluateAsync(
                "() => { const a = document.querySelector('.messages-area'); chatScroll.scrollToBottomIfSticky(a); chatScroll.scrollToTurn(0); }");
            await WaitForQuestionAtTheTopAsync(page, words[0]);

            // Pointing at the middle of the rail previews the second turn: what was asked and its answer.
            var rail = (await track.BoundingBoxAsync())!;
            await track.HoverAsync(new LocatorHoverOptions { Position = new Position { X = 6, Y = rail.Height / 2 } });
            await Assertions.Expect(page.Locator(".turn-rail-preview .asked")).ToContainTextAsync(words[1]);
            await Assertions.Expect(page.Locator(".turn-rail-preview .answered")).ToContainTextAsync(words[1]);

            await track.ClickAsync(new LocatorClickOptions { Position = new Position { X = 6, Y = 1 } });
            await WaitForQuestionAtTheTopAsync(page, words[0]);
            await WaitForLitAsync(page, [true, false, false]);
            await Assertions.Expect(page.Locator(".scroll-to-end")).ToBeVisibleAsync();

            // Next turn steps from the turn being read to the one after it.
            await page.Locator(".turn-rail-nav.next").ClickAsync();
            await WaitForQuestionAtTheTopAsync(page, words[1]);

            await page.Locator(".scroll-to-end").ClickAsync();
            await WaitForTheEndAsync(page);
            await Assertions.Expect(page.Locator(".scroll-to-end")).ToBeHiddenAsync();
            await WaitForLitAsync(page, [false, false, true]);

            // A row at the end growing with nothing rendered (a picture loading) is followed too, even with a scroll
            // in the same frame read before the growth is followed: the last step of a smooth scroll, which once in a
            // loaded run took the distance the row grew by for the reader leaving the end.
            await page.WaitForFunctionAsync("() => !window.chatScroll._glide");
            await page.EvaluateAsync(
                """
                () => {
                    const grow = document.createElement('style');
                    grow.textContent = '.messages-area > *:last-child { min-height: 900px; }';
                    document.head.appendChild(grow);
                    document.querySelector('.messages-area').dispatchEvent(new Event('scroll'));
                }
                """);
            await WaitForTheEndAsync(page);

            // And a reader leaving the end slowly — a scrollbar dragged, a finger eased up, a pixel a frame — has left
            // it: following is left by moving up, however small each step. Ten pixels past the zone counted as the
            // end (chat-scroll.js _followZone).
            await page.EvaluateAsync(
                """
                () => new Promise(done => {
                    const area = document.querySelector('.messages-area');
                    let frames = 60;
                    const step = () => {
                        area.scrollTop -= 1;
                        if (--frames > 0) requestAnimationFrame(step); else requestAnimationFrame(() => done());
                    };
                    requestAnimationFrame(step);
                })
                """);
            await page.WaitForFunctionAsync("() => !window.chatScroll._stickyState");
            await Assertions.Expect(page.Locator(".scroll-to-end")).ToBeVisibleAsync();
            await page.Locator(".scroll-to-end").ClickAsync();
            await WaitForTheEndAsync(page);

            // Every row but the last is tall, so the reply streaming into the last one still grows the
            // conversation.
            await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = ".messages-area > *:last-child { min-height: 0; }" });
            await SendAsync(page, "Write a very long and detailed story about a lighthouse keeper. Do not call any tools.");
            var stop = page.Locator("[data-testid=composer-cancel]");
            await stop.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-writing")).ToHaveCountAsync(1,
                new LocatorAssertionsToHaveCountOptions { Timeout = 120_000 });

            try
            {
                await Assertions.Expect(page.Locator(".turn-rail-mark")).ToHaveCountAsync(4);
                await track.ClickAsync(new LocatorClickOptions { Position = new Position { X = 6, Y = 1 } });
                await WaitForQuestionAtTheTopAsync(page, words[0]);
                await WaitForGrowthAsync(page);
                await WaitForQuestionAtTheTopAsync(page, words[0]);

                await page.Locator(".scroll-to-end").ClickAsync();
                await WaitForTheEndAsync(page);
                await WaitForGrowthAsync(page);
                await WaitForTheEndAsync(page);
            }
            catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
            {
                // Once in a loaded run the end stopped being followed after the pill was pressed mid-reply.
                throw new TimeoutException($"{ex.Message}\nFollowing: {await FollowingTraceAsync(page)}", ex);
            }
            finally
            {
                await ClickThroughApprovalsAsync(page, stop);
                await IdleAsync(page);
            }
        }, (1280, 640));
    }

    // A phone has no pointer to hover with: the rail is a thin one at the edge, a tap on a strip jumps to
    // its turn, and no preview is drawn.
    // A desktop whose screen is also touched says its main way in is a finger, and has a mouse all the
    // same: the pointer on the rail is that mouse, and it previews as on any desktop. One such desktop
    // showed no preview for weeks.
    [SkippableFact]
    public async Task OnADesktopWithATouchScreen_TheMouseOnTheRailStillPreviewsItsTurn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var signedIn = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());

        // Blink's own words for it (third_party/blink/public/mojom/webpreferences): hover none 1 and
        // hover 2, pointer coarse 2 and fine 4; the main one of each, then all there are. Chromium takes
        // them per process, and touch emulation says there is no mouse at all.
        await using var browser = await fixture.Browser.BrowserType.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false",
            Args =
            [
                "--blink-settings=primaryHoverType=1,primaryPointerType=2,availableHoverTypes=3,availablePointerTypes=6"
            ]
        });
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true,
            ServiceWorkers = ServiceWorkerPolicy.Block,
            ViewportSize = new ViewportSize { Width = 1280, Height = 640 }
        });
        await context.AddCookiesAsync((await signedIn.Context.CookiesAsync()).Select(c => new Cookie
        {
            Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path, Expires = c.Expires,
            HttpOnly = c.HttpOnly, Secure = c.Secure, SameSite = c.SameSite
        }));
        var page = await context.NewPageAsync();
        (await page.EvaluateAsync<string>(
                "() => [matchMedia('(hover: hover)').matches, matchMedia('(pointer: fine)').matches, matchMedia('(any-hover: hover)').matches, matchMedia('(any-pointer: fine)').matches].join()"))
            .ShouldBe("false,false,true,true", "the browser is not one whose main way in is a finger beside a mouse");
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var words = await ThreeTurnsAsync(page);

        var track = page.Locator(".turn-rail-track");
        var rail = (await track.BoundingBoxAsync())!;
        await track.HoverAsync(new LocatorHoverOptions { Position = new Position { X = 6, Y = rail.Height / 2 } });

        await Assertions.Expect(page.Locator(".turn-rail-preview")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".turn-rail-preview .asked")).ToContainTextAsync(words[1]);
        await Assertions.Expect(page.Locator(".turn-rail-nav.next")).ToBeVisibleAsync();
    }

    [SkippableFact]
    public async Task OnAPhone_TappingAStripJumpsToItsTurn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await StandingPage.RunAsync(fixture, async page =>
        {
            var words = await ThreeTurnsAsync(page);

            var rail = (await page.Locator(".turn-rail-track").BoundingBoxAsync())!;
            await page.Touchscreen.TapAsync(rail.X + rail.Width / 2, rail.Y + 1);

            await WaitForQuestionAtTheTopAsync(page, words[0]);
            await WaitForLitAsync(page, [true, false, false]);
            await Assertions.Expect(page.Locator(".turn-rail-preview")).ToBeHiddenAsync();

            var pill = (await page.Locator(".scroll-to-end").BoundingBoxAsync())!;
            await page.Touchscreen.TapAsync(pill.X + pill.Width / 2, pill.Y + pill.Height / 2);
            await WaitForTheEndAsync(page);
        }, isMobile: true);
    }

    // Three answered turns, each row made tall so the conversation overflows whatever the viewport: the
    // claims are about which turns are on screen, and three short replies fit on any of them.
    private static async Task<string[]> ThreeTurnsAsync(IPage page)
    {
        var tag = Guid.NewGuid().ToString("N")[..4];
        string[] words = [$"Rail{tag}One", $"Rail{tag}Two", $"Rail{tag}Three"];
        foreach (var word in words)
        {
            await SendAsync(page, $"Reply with only the word {word}");
            await WaitForAsync(page, () => AnswerTo(page, word), $"the answer {word}");
            await IdleAsync(page);
        }

        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = ".messages-area > * { min-height: 420px; }" });
        var overflows = await page.EvaluateAsync<bool>(
            "() => { const a = document.querySelector('.messages-area'); return a.scrollHeight > a.clientHeight * 3; }");
        overflows.ShouldBeTrue("the conversation does not overflow, so the rail's claims would prove nothing");

        await page.EvaluateAsync("() => { const a = document.querySelector('.messages-area'); a.scrollTop = a.scrollHeight; }");
        await WaitForTheEndAsync(page);
        return words;
    }

    // The turn's first row, not its bubble: the rows are stretched, and a person's bubble sits at the foot
    // of its row.
    private static Task WaitForQuestionAtTheTopAsync(IPage page, string word) =>
        page.WaitForFunctionAsync(
            """
            word => {
                const area = document.querySelector('.messages-area');
                const asked = [...area.querySelectorAll('[data-turn]')].find(row => row.innerText.includes(word));
                if (!asked) return false;
                const offset = asked.getBoundingClientRect().top - area.getBoundingClientRect().top;
                return offset >= 0 && offset < 80;
            }
            """,
            word,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

    // Every change of whether the conversation follows its end, with what the scroll was doing then: what a
    // wait for the end that timed out reports.
    private static Task TraceFollowingAsync(IPage page) =>
        page.EvaluateAsync(
            """
            () => {
                const scroll = window.chatScroll;
                const trace = window.__following = [];
                let sticky = scroll._stickyState;
                Object.defineProperty(scroll, '_stickyState', {
                    get: () => sticky,
                    set: value => {
                        const a = document.querySelector('.messages-area');
                        if (value !== sticky) trace.push(`${Math.round(performance.now())}ms ${value ? 'follows' : 'stops'}`
                            + ` (glide ${!!scroll._glide}, ${Math.round(a.scrollHeight - a.scrollTop - a.clientHeight)}px from the end)`);
                        sticky = value;
                    }
                });
                // And every change of the conversation's height, with where the view stood a frame later.
                const area = document.querySelector('.messages-area');
                let height = area.scrollHeight;
                const grown = new ResizeObserver(() => {
                    if (area.scrollHeight === height) return;
                    height = area.scrollHeight;
                    const at = Math.round(performance.now());
                    requestAnimationFrame(() => trace.push(`${at}ms grew to ${height}`
                        + ` (${Math.round(area.scrollHeight - area.scrollTop - area.clientHeight)}px from the end a frame later)`));
                });
                for (const child of area.children) grown.observe(child);
            }
            """);

    private static async Task<string> FollowingTraceAsync(IPage page) =>
        await page.EvaluateAsync<string>(
            """
            () => {
                const a = document.querySelector('.messages-area');
                return (window.__following ?? []).join('; ') + `; now ${window.chatScroll._stickyState ? 'following' : 'not following'},`
                    + ` glide ${!!window.chatScroll._glide}, ${Math.round(a.scrollHeight - a.scrollTop - a.clientHeight)}px from the end`;
            }
            """);

    private static async Task WaitForGrowthAsync(IPage page)
    {
        var height = await page.EvaluateAsync<double>("() => document.querySelector('.messages-area').scrollHeight");
        await page.WaitForFunctionAsync(
            "height => document.querySelector('.messages-area').scrollHeight > height + 40",
            height,
            new PageWaitForFunctionOptions { Timeout = 60_000 });
    }

    // Says, if the end is never reached, how following went (once in a loaded run a row grown at the end was
    // not followed).
    private static async Task WaitForTheEndAsync(IPage page)
    {
        try
        {
            await page.WaitForFunctionAsync(
                "() => { const a = document.querySelector('.messages-area'); return a.scrollHeight - a.scrollTop - a.clientHeight <= 2; }",
                null,
                new PageWaitForFunctionOptions { Timeout = 10_000 });
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}\nFollowing: {await FollowingTraceAsync(page)}", ex);
        }
    }

    private static Task WaitForLitAsync(IPage page, bool[] lit) =>
        page.WaitForFunctionAsync(
            """
            lit => {
                const marks = [...document.querySelectorAll('.turn-rail-mark')];
                return marks.length === lit.length && marks.every((m, i) => (m.dataset.inView === 'true') === lit[i]);
            }
            """,
            lit,
            new PageWaitForFunctionOptions { Timeout = 10_000 });
}