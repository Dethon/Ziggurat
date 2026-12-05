using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A video the model reads (the reader agent reads the vault unasked) is made small in the agent's container (its image's ffmpeg) and shown to the
// model as a clip after the round's tool results; the chat shows the same clip in the call that read it,
// playable, as it shows a picture the model read — live, and again after a reload.
[Collection(WebChatE2ECollections.Attachments)]
[Trait("Category", "E2E")]
public class ReadVideoE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task AReadVideo_ReachesTheModelAsAClip_AndPlaysInItsCall_LiveAndAfterAReload()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        var tag = Guid.NewGuid().ToString("N")[..4];
        var path = $"/vault/clips-{tag}/meal.mp4";
        await fixture.PutVaultFileAsync($"clips-{tag}/meal.mp4", await TestClips.WithSound());
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        await ClickThroughApprovalsAsync(page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = "Reader Agent" }));
        var topic = $"Video {tag}";

        try
        {
            await SendAsync(page, $"{topic}: You MUST call a tool now. Use your file_read tool on {path}. Then reply with the word SEEN{tag}.");
            await Assertions.Expect(page.Locator(".chat-message.assistant").Last)
                .ToContainTextAsync($"SEEN{tag}", new LocatorAssertionsToContainTextOptions { Timeout = 120_000 });
            await IdleAsync(page);

            // The fake model counts the clips it was sent after the read: one, so the clip left the result.
            var said = (await Conversation(page)).Last();
            if (!said.StartsWith($"assistant: SEEN{tag} watched 1", StringComparison.Ordinal))
            {
                var group = page.Locator(".turn-activity").Last;
                await group.Locator(".activity-header").ClickAsync();
                await group.Locator(".tool-call-header").ClickAsync();
                var log = string.Join("\n", (await fixture.AgentLogAsync()).Where(l => l.Contains("video", StringComparison.OrdinalIgnoreCase)).TakeLast(20));
                throw new Xunit.Sdk.XunitException($"The model was not shown the clip: {said}\n{await group.InnerTextAsync()}\n{log}");
            }
            await ShowsTheClipAsync(page);

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await DismissApprovalOverlayAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            await UserMessage(page, topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
            await ShowsTheClipAsync(page);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // The group says a video was shown, the folded call shows its first frame, and the opened call plays
    // the clip itself: an H.264 MP4 the browser reads the length of.
    private static async Task ShowsTheClipAsync(IPage page)
    {
        var group = page.Locator(".turn-activity").Last;
        await Assertions.Expect(group.Locator(".activity-pictures")).ToHaveAttributeAsync("title", "1 video");
        // Anchored right, beside the chevron, whatever the header says to its left: never adrift in
        // the middle of a live preview's line.
        var gap = await group.Locator(".activity-header").EvaluateAsync<double>(
            """
            header => header.querySelector('.toggle-icon').getBoundingClientRect().left
                - header.querySelector('.activity-pictures').getBoundingClientRect().right
            """);
        gap.ShouldBeLessThan(40);
        await group.Locator(".activity-header").ClickAsync();
        var call = group.Locator(".tool-call");
        await Assertions.Expect(call).ToHaveClassAsync(new Regex(@"\bdone\b"));
        await Assertions.Expect(call.Locator(".picture-badge")).ToHaveAttributeAsync("title", "1 video");
        await Assertions.Expect(call.Locator(".picture-badge video")).ToHaveCountAsync(1);
        await call.Locator(".tool-call-header").ClickAsync();
        await Assertions.Expect(call.Locator(".tool-section-label", new LocatorLocatorOptions { HasText = "Video" })).ToHaveCountAsync(1);
        var clip = call.Locator(".tool-call-images video.attachment-clip");
        await Assertions.Expect(clip).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        var seconds = 0d;
        await Eventually.Until(async () =>
        {
            seconds = await clip.EvaluateAsync<double>("v => v.readyState >= 1 ? v.duration : 0");
            return seconds > 0;
        }, "the clip's metadata loads in the browser");
        seconds.ShouldBe(4, tolerance: 0.5);
    }
}