using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatConversationE2ETests;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The app opened again: the screen the person left is painted before the runtime is up, and the app
// that then mounts shows the same conversation from what the device kept, with no spinner between.
[Collection(WebChatE2ECollections.Conversation)]
[Trait("Category", "E2E")]
public class WebChatLastVisitE2ETests(WebChatE2EFixture fixture)
{
    private static readonly Regex _runtime = new("/_framework/dotnet");

    [SkippableFact]
    public async Task TheAppOpenedAgain_PaintsTheLastScreenBeforeItsRuntime_AndTakesOverOnTheSameConversation()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        await QueueE2E.SendAsync(page, $"visit {tag}. Reply with one word. Do not call any tools.");
        var asked = page.Locator("#app .chat-message.user", new PageLocatorOptions { HasText = $"visit {tag}" });
        await WaitForTurnKeptAsync(page, asked);

        await KeepTheScreenAsync(page, $"visit {tag}");
        var runtime = await HoldTheRuntimeAsync(page);
        await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });

        var painted = page.Locator("#last-screen .chat-message.user", new PageLocatorOptions { HasText = $"visit {tag}" });
        await Assertions.Expect(painted).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        (await painted.EvaluateAsync<string>("message => getComputedStyle(message).animationDuration")).ShouldBe("0s");
        await Assertions.Expect(page.Locator("#app .main-layout")).ToHaveCountAsync(0);

        runtime.SetResult();

        await Assertions.Expect(page.Locator("#last-screen"))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        await Assertions.Expect(asked).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#app .loading-screen")).ToHaveCountAsync(0);

        // What was already on screen does not arrive again: a message fades and slides in as it is
        // drawn, and the whole conversation doing so under the painted one as it left was a flicker.
        // Neither does it when the hub's copy takes the device's place; what is said next still does.
        await QueueE2E.DrawnFromTheHubAsync(page);
        (await EntrancesAsync(page)).ShouldAllBe(duration => duration == "0s");
        await QueueE2E.SendAsync(page, $"after {tag}. Reply with one word. Do not call any tools.");
        var next = page.Locator("#app .chat-message.user", new PageLocatorOptions { HasText = $"after {tag}" });
        await next.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        (await next.EvaluateAsync<string>("message => getComputedStyle(message).animationDuration")).ShouldBe("0.3s");
    }

    private static Task<string[]> EntrancesAsync(IPage page) =>
        page.Locator("#app .chat-message, #app .turn-activity")
            .EvaluateAllAsync<string[]>("drawn => drawn.map(one => getComputedStyle(one).animationDuration)");

    // What is painted is markup the page stored and parses again, which is the one way a message's
    // markup could reach the page as markup (pass 18): whatever the storage holds, nothing in it runs.
    [SkippableFact]
    public async Task APaintedScreen_RunsNothing_WhateverTheDeviceHolds()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        await page.EvaluateAsync(
            """
            () => window.lastVisit.write('screen:' + (location.pathname.split('/')[1] || 'default'), JSON.stringify({
                accent: 'red;background:url(javascript:1)',
                html: `<div class="main-layout"><p class="painted">painted</p>
                       <img src="x" onerror="document.documentElement.dataset.xss='ran'">
                       <script>document.documentElement.dataset.xss='ran'</script>
                       <a class="link" href="javascript:document.documentElement.dataset.xss='ran'">go</a>
                       <iframe srcdoc="<script>parent.document.documentElement.dataset.xss='ran'</script>"></iframe>
                       <svg><script>document.documentElement.dataset.xss='ran'</script></svg></div>`
            }))
            """);

        var runtime = await HoldTheRuntimeAsync(page);
        await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });

        await Assertions.Expect(page.Locator("#last-screen .painted"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Eventually.Settle();
        (await page.EvaluateAsync<string?>("() => document.documentElement.dataset.xss ?? null")).ShouldBeNull();
        (await page.Locator("#last-screen script, #last-screen iframe, #last-screen [onerror], #last-screen [href^='javascript']")
            .CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<bool>("() => document.getElementById('last-screen').inert")).ShouldBeTrue();
        runtime.SetResult();
        await Assertions.Expect(page.Locator("#last-screen"))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }

    // The visit is written a moment after the page settles, and the screen as the page is left: the
    // page says it is being left, and the wait is for what the device then holds.
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(200);

    private static async Task KeepTheScreenAsync(IPage page, string shown)
    {
        const string slug = "(location.pathname.split('/')[1] || 'default')";
        await Eventually.Until(
            async () => await page.EvaluateAsync<bool>(
                $"async () => (await window.lastVisit.read('visit:' + {slug}))?.includes('\"openTopicId\":\"') === true"),
            "the visit to be kept", _budget, _poll);
        await Eventually.Until(
            async () => await page.EvaluateAsync<bool>(
                $$"""
                async shown => {
                    window.dispatchEvent(new Event('pagehide'));
                    return (await window.lastVisit.read('screen:' + {{slug}}))?.includes(shown) === true;
                }
                """,
                JsonSerializer.Serialize(shown)[1..^1]),
            "the screen to be kept", _budget, _poll);
    }

    private static async Task<TaskCompletionSource> HoldTheRuntimeAsync(IPage page)
    {
        var release = new TaskCompletionSource();
        await page.RouteAsync(_runtime, async route =>
        {
            await release.Task;
            await route.ContinueAsync();
        });
        return release;
    }
}