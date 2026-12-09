using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// What the hearth draws stays on the screen: the desktop rail's model chip on a line of its own, its
// search row at its fullest, both inside the rail, and a tooltip inside the phone's screen. The rail's owner is the stack's second household's
// (PersonElsewhereAsync), since the fullest row needs a sees-all grant, which renews every open page of
// the household; the tooltip's reader changes nobody and is one of the home's.
[Collection(WebChatE2ECollections.Members)]
[Trait("Category", "E2E")]
public sealed partial class HearthLayoutE2ETests(WebChatE2EFixture fixture) : HearthE2EBase
{
    // The search row holds the search, the household filter of someone who sees every topic and the
    // archive toggle; the model chip shared it once, and an overridden model's name had a sliver of
    // it, ellipsed to a few letters. It has a line of its own under the agents, names the model at
    // default too, and names an override in full; it and the menu hanging from it stay inside the
    // 320 px rail, which they once ran past, the menu past the screen's left edge too.
    [SkippableFact]
    public async Task TheModelChip_HasALineOfItsOwn_AndStaysInsideTheDesktopRail()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var name = $"Owner {tag}";
        var page = await fixture.CreatePageSignedInAsync((await fixture.PersonElsewhereAsync(name, "owner")).Session);
        await page.SetViewportSizeAsync(1280, 800);

        await page.GotoAsync(fixture.DefaultSpaceUrl + "admin/members");
        await Assertions.Expect(page).ToHaveURLAsync(MembersPage(), new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        var row = page.GetByRole(AriaRole.Article, new PageGetByRoleOptions { Name = name });
        await row.GetByLabel("Sees all conversations").SetCheckedAsync(true, new LocatorSetCheckedOptions { Timeout = 60_000 });
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Saved.");

        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);
        await Assertions.Expect(page.GetByLabel("Whose conversations"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });

        // Whisper and Kokoro are each household's own voice server's, and this household, the stack's
        // second, runs none: its composer offers neither a microphone nor voice mode, and Send holds
        // the spot, as it does for somebody who never dictates. Read here, on a page of that household
        // already open: a page of its own was a sign-in and a boot for this glance.
        var waiting = new LocatorAssertionsToBeHiddenOptions { Timeout = 60_000 };
        await Assertions.Expect(page.Locator("[data-testid=dictation-mic]")).ToBeHiddenAsync(waiting);
        await Assertions.Expect(page.Locator("[data-testid=voice-mode]")).ToBeHiddenAsync(waiting);
        await Assertions.Expect(page.Locator("[data-testid=composer-send]")).ToBeVisibleAsync();

        // The rail's chip: the phone's rides the peek bar, outside the sheet's body.
        const string chipSelector = ".hearth-body .agent-config-trigger";
        var trigger = page.Locator(chipSelector);
        await Assertions.Expect(trigger).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(trigger.Locator(".agent-config-summary")).ToBeVisibleAsync();
        await trigger.ClickAsync();
        await page.Locator(".hearth-body .agent-config-combo-trigger").ClickAsync();

        // Each group of the list names who made its models, in the order the stack's configuration does.
        (await page.Locator(".hearth-body .agent-config-item-creator").AllTextContentsAsync())
            .ShouldBe(["DeepSeek", "Google"]);

        // The longest name the agent offers that is not its default, so the chip names it.
        var items = page.Locator(".hearth-body .agent-config-item:not(.on)");
        await Assertions.Expect(items.First).ToBeVisibleAsync();
        var names = await items.Locator(".agent-config-item-name").AllTextContentsAsync();
        var longest = names.OrderByDescending(n => n.Length).First();
        await items.Filter(new LocatorFilterOptions { HasText = longest }).First.ClickAsync();
        await Assertions.Expect(page.Locator(".hearth-body .agent-config-trigger.overridden")).ToBeVisibleAsync();

        var summary = page.Locator(".hearth-body .agent-config-summary");
        await Assertions.Expect(summary).ToContainTextAsync(longest);
        var clipped = await summary.EvaluateAsync<bool>("e => e.scrollWidth > e.clientWidth");
        clipped.ShouldBeFalse($"the chip ellipses \"{await summary.TextContentAsync()}\"");

        var search = (await page.Locator(".hearth-search").BoundingBoxAsync())!;
        var chipBox = (await trigger.BoundingBoxAsync())!;
        (chipBox.Y + chipBox.Height <= search.Y || chipBox.Y >= search.Y + search.Height).ShouldBeTrue(
            $"the chip spans {chipBox.Y}-{chipBox.Y + chipBox.Height}, the search row {search.Y}-{search.Y + search.Height}");

        var rail = await BoxOfAsync(page, ".hearth");
        var chip = await BoxOfAsync(page, chipSelector);
        var menu = await BoxOfAsync(page, ".hearth-body .agent-config-menu");
        chip.Left.ShouldBeGreaterThanOrEqualTo(rail.Left, $"the chip starts at {chip.Left}, the rail at {rail.Left}");
        chip.Right.ShouldBeLessThanOrEqualTo(rail.Right, $"the chip ends at {chip.Right}, the rail at {rail.Right}");
        menu.Left.ShouldBeGreaterThanOrEqualTo(rail.Left, $"the menu starts at {menu.Left}, the rail at {rail.Left}");
        menu.Right.ShouldBeLessThanOrEqualTo(rail.Right, $"the menu ends at {menu.Right}, the rail at {rail.Right}");
    }

    // The archive toggle is the last control of the phone's search row, and its tooltip started under the
    // finger and ran off the right of the screen; drawn inside the sheet, which is transformed, it was
    // placed in the sheet's box rather than the screen's too. A tap here toggles the archive, and the list
    // that moves under the emulated pointer hides the tooltip before it shows, so the pointer rests on
    // the toggle's right edge instead: where it is drawn is the same, and read as it is shown.
    [SkippableFact]
    public async Task TheArchiveTogglesTooltip_IsDrawnInsideThePhonesScreen()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex(), hasTouch: true, isMobile: true);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);
        await TapHearthHandleAsync(page);
        await TapHearthHandleAsync(page);
        await Assertions.Expect(page.Locator(".hearth.detent-full"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".hearth-archive-toggle")).ToBeVisibleAsync();

        await page.EvaluateAsync(
            """
            () => {
                const tip = document.getElementById('tooltip');
                window.__tooltipShown = null;
                window.__entered = [];
                document.addEventListener('mouseenter', e => window.__entered.push(e.target.className ?? e.target.nodeName), true);
                new MutationObserver(() => {
                    if (tip.classList.contains('visible')) {
                        const r = tip.getBoundingClientRect();
                        window.__tooltipShown = { left: r.left, right: r.right, top: r.top, bottom: r.bottom,
                                                  width: window.innerWidth, height: window.innerHeight };
                    }
                }).observe(tip, { attributes: true, attributeFilter: ['class'] });
            }
            """);
        // The detent's class lands as the sheet starts sliding, so the toggle is measured once it holds still.
        var box = (await page.EvaluateAsync<JsonElement>(
            """
            () => new Promise(done => {
                let last = null, still = 0;
                const look = () => {
                    const r = document.querySelector('.hearth-archive-toggle').getBoundingClientRect();
                    still = last && last.x === r.x && last.y === r.y ? still + 1 : 0;
                    last = r;
                    if (still >= 5) done({ x: r.x, y: r.y, width: r.width, height: r.height });
                    else requestAnimationFrame(look);
                };
                requestAnimationFrame(look);
            })
            """));
        var (x, y) = ((float)(box.GetProperty("x").GetDouble() + box.GetProperty("width").GetDouble() - 2),
            (float)(box.GetProperty("y").GetDouble() + box.GetProperty("height").GetDouble() / 2));
        var toggleTop = box.GetProperty("y").GetDouble();
        await page.Mouse.MoveAsync(x, y);
        try
        {
            await page.WaitForFunctionAsync("() => window.__tooltipShown !== null");
        }
        catch (TimeoutException)
        {
            var seen = await page.EvaluateAsync<string>(
                $"() => JSON.stringify({{ entered: window.__entered, under: document.elementFromPoint({x.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {y.ToString(System.Globalization.CultureInfo.InvariantCulture)})?.className, tip: document.getElementById('tooltip')?.className }})");
            throw new TimeoutException($"No tooltip was shown over the archive toggle; the page saw {seen}");
        }

        var shown = await page.EvaluateAsync<JsonElement>("() => window.__tooltipShown");
        double of(string side) => shown.GetProperty(side).GetDouble();
        of("left").ShouldBeGreaterThanOrEqualTo(0, $"the tooltip starts at {of("left")}");
        of("right").ShouldBeLessThanOrEqualTo(of("width"), $"the tooltip ends at {of("right")} on a screen {of("width")} wide");
        of("bottom").ShouldBeLessThanOrEqualTo(toggleTop, $"the tooltip ends at {of("bottom")}, below the top of the toggle it names at {toggleTop}");
    }

    private static async Task<(double Left, double Right)> BoxOfAsync(IPage page, string selector)
    {
        var box = (await page.Locator(selector).First.BoundingBoxAsync())!;
        return (box.X, box.X + box.Width);
    }

    [GeneratedRegex("/admin/members$")]
    private static partial Regex MembersPage();
}