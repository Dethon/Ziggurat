using System.Diagnostics;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.WebChat;

namespace Tests.Integration.Fixtures;

// The E2E suite's one guard for a click: what it promises when the click is slower than its own timeout.
[Trait("Category", "Integration")]
public class ClickThroughApprovalsTests
{
    // A click is acknowledged once the page has run what it set off, and a busy machine runs a Blazor
    // handler slowly: the click lands, its five seconds run out, and the handler then takes the control
    // away (Send hides once the composer is empty; a conversation's name turns into its editor). Tried
    // again, the guard waited a minute for a control that was never coming back and failed a click that
    // had worked.
    [Fact]
    public async Task AClickThatLandsButOutlastsItsTimeout_AndTakesItsTargetAway_IsNotMadeAgain()
    {
        await using var browser = await SharedChromium.LeaseAsync();
        var page = await browser.NewPageAsync();
        await page.SetContentAsync(
            """
            <button id="send" onclick="const end = Date.now() + 1500; while (Date.now() < end) {} this.hidden = true; window.clicks = (window.clicks || 0) + 1">Send</button>
            """);

        var clock = Stopwatch.StartNew();
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.GetByRole(AriaRole.Button, new() { Name = "Send" }), clickTimeoutMs: 500);

        (await page.EvaluateAsync<int>("() => window.clicks")).ShouldBe(1);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }
}