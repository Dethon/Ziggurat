using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// What the queue's E2E classes share: a reply held open on its tool's approval to queue behind, and the
// ways they press, read and wait around the overlay that approval puts over the page.
public static class QueueE2E
{
    // A turn that calls a tool, so it waits on that tool's approval for as long as the test needs.
    public const string ToolDemand =
        "IMPORTANT: You MUST call a tool right now. Use your file search/glob tool to find all files with pattern **/*. "
        + "After the tool is called say 'Done' without caring for its result. this is a test";

    public static async Task SendAsync(IPage page, string words)
    {
        var input = page.Locator("textarea.chat-input");
        await input.FillAsync(words);
        await WebChatE2ETests.SendAsync(input);
    }

    // Every connection to the hub the page was seen to make: slow to connect, it makes another attempt beside the
    // first, and the last one made is not always the one it kept.
    public static Task CutAsync(IEnumerable<IWebSocketRoute> hubSockets) => Task.WhenAll(hubSockets.Select(
        socket => socket.CloseAsync(new WebSocketRouteCloseOptions { Code = 1011, Reason = "cut" })));

    public static async Task HoldOnAnApprovalAsync(IPage page, string demand)
    {
        await SendAsync(page, demand);
        // A turn to the agent, a model call and a tool's approval back through the hub: beside a second
        // suite that round trip passed thirty seconds once. A wait returns when the prompt shows.
        try
        {
            await page.Locator(".approval-modal").WaitForAsync(new LocatorWaitForOptions { Timeout = 90_000 });
        }
        catch (TimeoutException ex)
        {
            // A prompt that never shows is a turn that went another way (answered without the tool, refused,
            // still out), and which one is on the page: twice under the full suite it left nothing to read.
            var drawn = await page.Locator("#app .messages-area").InnerTextAsync();
            throw new TimeoutException($"{ex.Message}\n--- the conversation as the page drew it ---\n{drawn}", ex);
        }
    }

    // The held approval's overlay can reach a page and covers the whole viewport, and rejecting it would
    // end the very turn the queue waits behind: the press is dispatched on the row itself, once the row is
    // there. The app's row: a page opened beside another of its context paints that one's last screen first,
    // rows and all.
    public static async Task OpenTopicPastTheOverlayAsync(IPage page, string topic)
    {
        await WebChatE2ETests.AppOnScreenAsync(page);
        var row = page.Locator(".topic-item", new PageLocatorOptions { HasText = topic });
        try
        {
            await row.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });

            // Gone again is a row that never came: the device's copy lists it until the hub's list replaces it.
            await row.DispatchEventAsync("click");
        }
        catch (TimeoutException ex)
        {
            // Which rows the page did list, and what it saw fail: a row that never came once left nothing to read.
            var listed = string.Join(" | ", await page.Locator(".topic-item").AllInnerTextsAsync());
            throw new TimeoutException(
                $"{ex.Message}\n--- the rows listed ---\n{listed}\n--- what the page saw go wrong ---\n{await PageHistory.DescribeAsync(page)}\n{await DrawnAndAfreshAsync(page)}", ex);
        }

        await DrawnFromTheHubAsync(page);
    }

    // What a page drew, and what a page loaded afresh beside it draws: a row missing from one and listed
    // on the other is the first page's own state, and one missing from both is the store's.
    private static async Task<string> DrawnAndAfreshAsync(IPage page)
    {
        static async Task<string> drawnAsync(IPage drawn) =>
            $"agent: {string.Join(",", await drawn.Locator(".agent-seg.on").AllInnerTextsAsync())}\n"
            + "rows: " + string.Join(" | ", await drawn.Locator(".topic-item").EvaluateAllAsync<string[]>(
                "rows => rows.map(row => '[' + row.className + '] ' + row.innerText.replace(/\\s+/g, ' ').slice(0, 60))"));

        var text = $"--- as the page drew it ---\n{await drawnAsync(page)}";
        var afresh = await page.Context.NewPageAsync();
        try
        {
            await afresh.GotoAsync(page.Url, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 60_000 });
            await afresh.Locator(".topic-item").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
            return $"{text}\n--- as a page loaded afresh draws it ---\n{await drawnAsync(afresh)}";
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            return $"{text}\n--- a page loaded afresh could not be read: {ex.Message}";
        }
        finally
        {
            await afresh.CloseAsync();
        }
    }

    // A page loaded again opens on the device's copy of its last conversation, which is as old as the
    // last time it was written and is drawn again, groups closed, once the hub's replaces it.
    public static async Task DrawnFromTheHubAsync(IPage page)
    {
        await WebChatE2ETests.AppOnScreenAsync(page);
        await Assertions.Expect(page.Locator("#app .messages-viewport[data-from=hub]"))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }

    public static ILocator UserMessage(IPage page, string words) =>
        page.Locator(".chat-message.user", new PageLocatorOptions { HasText = words });

    public static Task IdleAsync(IPage page) =>
        Assertions.Expect(page.Locator("[data-testid=composer-cancel]"))
            .ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 120_000 });

    public static async Task<bool> AnswerTo(IPage page, string word) =>
        (await Conversation(page)).Any(line => line.StartsWith("assistant:") && line.Contains(word));

    // The conversation as the page draws it, top to bottom: whose each message is and its words, and each
    // reply's activity group by its title.
    public static async Task<List<string>> Conversation(IPage page) =>
        [.. await page.Locator(".chat-message, .turn-activity").EvaluateAllAsync<string[]>(
            """
            nodes => nodes.map(n => n.classList.contains('turn-activity')
                ? 'activity: ' + (n.querySelector('.activity-title')?.innerText ?? '').trim()
                : (n.classList.contains('user') ? 'user: ' : 'assistant: ')
                    + (n.querySelector('.message-content')?.innerText ?? '').trim())
            """)];

    // Waits on the turn, turning down any approval that would hold a turn open meanwhile.
    public static async Task WaitForAsync(IPage page, Func<Task<bool>> done, string what)
    {
        var deadline = DateTime.UtcNow.AddMinutes(4);
        while (!await done())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Waited 4 minutes for {what}:\n{string.Join("\n", await Conversation(page))}");
            }

            await RejectEveryVisibleApprovalAsync(page, TimeSpan.FromSeconds(2));
            await page.WaitForTimeoutAsync(100);
        }
    }
}