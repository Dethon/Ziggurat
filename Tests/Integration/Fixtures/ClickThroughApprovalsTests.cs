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

    // The same, but the handler had yet to run as the click was given up on: its target was still there, and gone by
    // the next look at it.
    [Fact]
    public async Task AClickThatLandsAfterItWasGivenUpOn_AndTakesItsTargetAway_IsNotWaitedForEither()
    {
        await using var browser = await SharedChromium.LeaseAsync();
        var page = await browser.NewPageAsync();
        // Gone as the approval that covers it is dismissed: later than the look after the click, sooner than the next.
        await page.SetContentAsync(
            """
            <button id="send">Send</button>
            <div class="approval-modal-overlay" style="position:fixed;inset:0;display:none">
              <div class="approval-modal" data-approval-id="one">
                <button class="btn-reject">Reject</button>
              </div>
            </div>
            <script>
              document.getElementById('send').addEventListener('mouseover', () =>
                document.querySelector('.approval-modal-overlay').style.display = 'block');
              document.querySelector('.btn-reject').addEventListener('click', () => {
                document.querySelector('.approval-modal-overlay').remove();
                document.getElementById('send').hidden = true;
              });
            </script>
            """);

        var clock = Stopwatch.StartNew();
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.GetByRole(AriaRole.Button, new() { Name = "Send" }), clickTimeoutMs: 500);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }
}