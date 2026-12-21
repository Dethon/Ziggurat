using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// Nothing on the page said how much of a conversation its model was reading, or what the conversation
// had cost. A pill over the conversation's corner now says what it reads as, as the agent counted it
// with each request, and opens what it has cost in all; a conversation opened again shows it at once,
// since it is the hub's to say and not what a page happened to watch.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class ContextMeterE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task AConversation_SaysWhatItReadsAs_AndOpensWhatItCost_AndSaysSoAgainWhenOpenedAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var topic = $"Metered {tag}";
        var pill = page.Locator(".context-meter-pill");
        var panel = page.Locator(".context-meter-panel");

        try
        {
            // Nothing was asked of a conversation not begun: there is nothing to say of it.
            await Assertions.Expect(pill).ToHaveCountAsync(0);

            // A round that calls a tool and the round that answers: two requests, counted as each answered.
            await HoldOnAnApprovalAsync(page, $"{topic}: {ToolDemand}");
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            await Assertions.Expect(pill.Locator(".context-meter-count"))
                .ToHaveTextAsync(new Regex(@"^\d"), new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
            await Assertions.Expect(panel).ToHaveCountAsync(0);

            await ClickThroughApprovalsAsync(page, pill);
            await Assertions.Expect(panel.Locator("[data-figure=input]")).ToHaveTextAsync(new Regex(@"^[1-9][\d,]*$"));
            await Assertions.Expect(panel.Locator("[data-figure=output]")).ToHaveTextAsync(new Regex(@"^[1-9][\d,]*$"));
            await Assertions.Expect(panel.Locator(".context-meter-note")).ToContainTextAsync(new Regex(@"Totals over [2-9] model requests"));

            // A press anywhere else shuts it.
            await page.Locator(".messages-area").ClickAsync(new LocatorClickOptions { Position = new Position { X = 80, Y = 300 } });
            await Assertions.Expect(panel).ToHaveCountAsync(0);

            // What the hub holds is what a page opening the conversation says, to the token.
            await fixture.RedisAsync(
                "HSET", await UsageKeyAsync(topic),
                "input", "2481300", "output", "31250", "cached", "2084292", "requests", "37",
                "context", "182349", "summarisedAt", "500000", "window", "1000000");
            await ReloadWebChatAsync(page);
            await DismissApprovalOverlayAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);

            await Assertions.Expect(pill.Locator(".context-meter-count"))
                .ToHaveTextAsync("182k", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
            await ClickThroughApprovalsAsync(page, pill);
            (await panel.Locator("dd, .context-meter-figure, .context-meter-limit").AllInnerTextsAsync())
                .Select(text => Regex.Replace(text, @"\s+", " ").Trim())
                .ShouldBe(["182,349", "36% Summarised at 500k", "2,481,300", "2,084,292", "31,250", "84%"]);
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(panel).ToHaveCountAsync(0);
            (await ClearOfTheFirstMessageAsync(page)).ShouldBeTrue();

            // A phone has the pill too, clear of the conversation's edge, and its panel fits the screen.
            await page.SetViewportSizeAsync(390, 844);
            await Assertions.Expect(pill).ToBeVisibleAsync();
            await ClickThroughApprovalsAsync(page, pill);
            var box = (await panel.BoundingBoxAsync()).ShouldNotBeNull();
            box.X.ShouldBeGreaterThanOrEqualTo(0);
            (box.X + box.Width).ShouldBeLessThanOrEqualTo(390);
            await page.Keyboard.PressAsync("Escape");
            (await ClearOfTheFirstMessageAsync(page)).ShouldBeTrue();
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // The pill floats over the conversation, and a conversation read from its top begins under it: its
    // first message, whose avatar stands in the same corner, is not behind it.
    private static Task<bool> ClearOfTheFirstMessageAsync(IPage page) =>
        page.EvaluateAsync<bool>(
            """
            () => {
                document.querySelector('.messages-area').scrollTop = 0;
                const pill = document.querySelector('.context-meter-pill').getBoundingClientRect();
                const first = document.querySelector('.chat-message').getBoundingClientRect();
                return pill.bottom <= first.top;
            }
            """);

    // The key the conversation's usage is kept under, found by the topic the page named after its first
    // message: the topic's record says which conversation it holds.
    private async Task<string> UsageKeyAsync(string topic)
    {
        const string find =
            """
            for _, key in ipairs(redis.call('KEYS', 'topic@*')) do
                local record = redis.call('GET', key)
                if record and string.find(record, ARGV[1], 1, true) then return record end
            end
            return ''
            """;
        var record = await fixture.RedisAsync("EVAL", find, "0", topic);
        string field(string name) => Regex.Match(record, $"\"{name}\":\"?([^\",}}]+)").Groups[1].Value;
        field("ChatId").ShouldNotBeNullOrEmpty($"No topic named {topic} in the store: {record}");
        return $"agent-usage:{field("AgentId")}:{field("ChatId")}:{field("ThreadId")}";
    }
}