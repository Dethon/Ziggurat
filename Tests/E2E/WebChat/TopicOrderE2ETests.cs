using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The list's order is the person's: a row dragged stays where it was put, whatever is said in any conversation
// since, on every page of theirs. What only a browser can show is the gesture itself (js/topic-order.js) against
// what else the same press means there: a click opens a conversation, a swipe scrolls the list, and a pull on a
// short one moves the sheet.
[Collection(WebChatE2ECollections.Flick)]
[Trait("Category", "E2E")]
public sealed class TopicOrderE2ETests(WebChatE2EFixture fixture) : HearthE2EBase
{
    [SkippableFact]
    public async Task ARowDraggedWithTheMouse_StaysWhereItWasPut_ThroughAReply_OnThePersonsOtherPage_AndAReload()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await CreateThreeAsync(page, tag);
            await OrderIsAsync(page, tag, "delta bravo alpha");

            await using var elsewhere = await fixture.OtherDeviceOfAsync(page);
            var other = await elsewhere.NewPageAsync();
            await OpenAsync(other);
            await OrderIsAsync(other, tag, "delta bravo alpha");

            await HoldWithTheMouseAsync(page, $"alpha {tag}", over: $"delta {tag}");
            await page.Keyboard.PressAsync("Escape");
            await PutDownAsync(page);
            await page.Mouse.UpAsync();
            await OrderIsAsync(page, tag, "delta bravo alpha");

            await HoldWithTheMouseAsync(page, $"alpha {tag}", over: $"delta {tag}");
            await page.Mouse.UpAsync();
            await PutDownAsync(page);
            await OrderIsAsync(page, tag, "alpha delta bravo");
            await OrderIsAsync(other, tag, "alpha delta bravo");

            // Neither release was a click on the row that was held.
            await Assertions.Expect(page.Locator(".topic-item.selected .topic-name")).ToContainTextAsync($"delta {tag}");

            // Written to, the last row stays last; begun, a conversation is at the head of the list.
            await WebChatE2ETests.ClickThroughApprovalsAsync(page, Row(page, $"bravo {tag}"));
            await Assertions.Expect(Row(page, $"bravo {tag}")).ToContainClassAsync("selected");
            var said = page.Locator(".chat-message.user", new PageLocatorOptions { HasText = "once more" });
            await page.Locator("textarea.chat-input").FillAsync("once more — answer in one short sentence.");
            await WebChatE2ETests.SendAsync(page.Locator("textarea.chat-input"));
            await said.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
            await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);
            await OrderIsAsync(page, tag, "alpha delta bravo");
            await CreateTopicAsync(page, $"gamma {tag} order test");
            await OrderIsAsync(page, tag, "gamma alpha delta bravo");
            await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);

            await WebChatE2ETests.ReloadWebChatAsync(page);
            await OrderIsAsync(page, tag, "gamma alpha delta bravo");
        });
    }

    [SkippableFact]
    public async Task OnAPhone_ARowHeldALongMoment_IsCarried_AndTheSheetStaysWhereItIs()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await CreateThreeAsync(page, tag);
            await TapHearthHandleAsync(page);
            await TapHearthHandleAsync(page);
            (await HearthFlickE2ETests.WaitForSheetSettledAsync(page)).SheetClass.ShouldContain("detent-full");
            await OrderIsAsync(page, tag, "delta bravo alpha");
            var cdp = await page.Context.NewCDPSessionAsync(page);

            // Down from the head of a list too short to scroll: without the long press it is the pull that puts
            // the sheet away.
            var from = await CentreAsync(page, $"delta {tag}");
            var to = await CentreAsync(page, $"alpha {tag}");
            await cdp.SendAsync("Input.dispatchTouchEvent", Touch("touchStart", from));
            await page.WaitForFunctionAsync("() => document.querySelector('.topic-item[data-lifted]')");
            foreach (var step in Enumerable.Range(1, 10))
            {
                await cdp.SendAsync("Input.dispatchTouchEvent", Touch("touchMove", (from.X, from.Y + (to.Y + 10 - from.Y) * step / 10)));
            }

            await MadeRoomAsync(page, $"alpha {tag}");
            await cdp.SendAsync("Input.dispatchTouchEvent", Touch("touchEnd"));

            await PutDownAsync(page);
            await OrderIsAsync(page, tag, "bravo alpha delta");
            (await DetentAsync(page)).ShouldBe("detent-full");
        }, isMobile: true);
    }

    private async Task OpenAsync(IPage page)
    {
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);
    }

    private static async Task CreateThreeAsync(IPage page, string tag)
    {
        await CreateTopicAsync(page, $"alpha {tag} order test");
        await CreateTopicAsync(page, $"bravo {tag} order test");
        await CreateTopicAsync(page, $"delta {tag} order test");
        await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);
    }

    private static ILocator Row(IPage page, string name) =>
        page.Locator(".topic-item", new PageLocatorOptions { HasText = name });

    private static async Task HoldWithTheMouseAsync(IPage page, string name, string over)
    {
        await WebChatE2ETests.DismissApprovalOverlayAsync(page);
        var from = await CentreAsync(page, name);
        var to = await CentreAsync(page, over);
        await page.Mouse.MoveAsync(from.X, from.Y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(to.X, to.Y - 10, new MouseMoveOptions { Steps = 10 });
        await MadeRoomAsync(page, over);
    }

    private static Task MadeRoomAsync(IPage page, string name) => page.WaitForFunctionAsync(
        "name => [...document.querySelectorAll('.topic-item')].some(r => r.textContent.includes(name) && r.style.transform)", name);

    private static Task PutDownAsync(IPage page) => page.WaitForFunctionAsync(
        "() => !document.querySelector('.topic-item[data-lifted], .hearth-rows[data-sorting]')");

    private static async Task OrderIsAsync(IPage page, string tag, string order)
    {
        try
        {
            await page.WaitForFunctionAsync(
                """
                ([tag, order]) => [...document.querySelectorAll('.topic-item .topic-name')]
                    .map(n => n.textContent.trim()).filter(n => n.includes(tag)).map(n => n.split(' ')[0]).join(' ') === order
                """,
                new[] { tag, order });
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"wanted '{order}', and the page was {await WebChatE2ETests.PageStateAsync(page)}");
        }
    }

    private static async Task<(float X, float Y)> CentreAsync(IPage page, string name)
    {
        var box = (await Row(page, name).BoundingBoxAsync())!;
        return (box.X + box.Width / 3, box.Y + box.Height / 2);
    }

    private static Dictionary<string, object> Touch(string type, params (float X, float Y)[] points) => new()
    {
        ["type"] = type,
        ["touchPoints"] = points.Select(p => HearthFlickE2ETests.Point(p.X, p.Y)).ToArray()
    };
}