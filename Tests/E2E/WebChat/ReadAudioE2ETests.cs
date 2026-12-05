using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A recording the model reads is made small in the agent's container (its image's ffmpeg, as MP3) and
// played to the model after the round's tool results; the chat plays the same MP3 in the call that read
// it, as it plays a read video's clip — live, and again after a reload.
[Collection(WebChatE2ECollections.Attachments)]
[Trait("Category", "E2E")]
public class ReadAudioE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task AReadRecording_ReachesTheModelAsAudio_AndPlaysInItsCall_LiveAndAfterAReload()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        var tag = Guid.NewGuid().ToString("N")[..4];
        var path = $"/vault/notes-{tag}/note.m4a";
        await fixture.PutVaultFileAsync($"notes-{tag}/note.m4a", await TestClips.Recording("m4a"));
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        await ClickThroughApprovalsAsync(page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = "Reader Agent" }));
        var topic = $"Recording {tag}";

        try
        {
            await SendAsync(page, $"{topic}: You MUST call a tool now. Use your file_read tool on {path}. Then reply with the word HEARD{tag}.");
            await Assertions.Expect(page.Locator(".chat-message.assistant").Last)
                .ToContainTextAsync($"HEARD{tag}", new LocatorAssertionsToContainTextOptions { Timeout = 120_000 });
            await IdleAsync(page);

            // The fake model counts the recordings it was played after the read: one, out of the result.
            var said = (await Conversation(page)).Last();
            if (!said.StartsWith($"assistant: HEARD{tag} heard 1", StringComparison.Ordinal))
            {
                var group = page.Locator(".turn-activity").Last;
                await group.Locator(".activity-header").ClickAsync();
                await group.Locator(".tool-call-header").ClickAsync();
                var log = string.Join("\n", (await fixture.AgentLogAsync())
                    .Where(l => l.Contains("recording", StringComparison.OrdinalIgnoreCase)).TakeLast(20));
                throw new Xunit.Sdk.XunitException($"The model was not played the recording: {said}\n{await group.InnerTextAsync()}\n{log}");
            }
            await PlaysTheRecordingAsync(page);

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await DismissApprovalOverlayAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            await UserMessage(page, topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
            await PlaysTheRecordingAsync(page);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // The group and the folded call say a recording was played, and the opened call plays it: an MP3
    // the browser reads the length of.
    private static async Task PlaysTheRecordingAsync(IPage page)
    {
        var group = page.Locator(".turn-activity").Last;
        await Assertions.Expect(group.Locator(".activity-pictures")).ToHaveAttributeAsync("title", "1 recording");
        await group.Locator(".activity-header").ClickAsync();
        var call = group.Locator(".tool-call");
        await Assertions.Expect(call).ToHaveClassAsync(new Regex(@"\bdone\b"));
        await Assertions.Expect(call.Locator(".picture-badge")).ToHaveAttributeAsync("title", "1 recording");
        // A recording has no miniature: the badge draws the waveform and never fetches it as a picture.
        await Assertions.Expect(call.Locator(".picture-badge svg")).ToHaveCountAsync(1);
        await Assertions.Expect(call.Locator(".picture-badge img, .picture-badge video")).ToHaveCountAsync(0);
        await call.Locator(".tool-call-header").ClickAsync();
        await Assertions.Expect(call.Locator(".tool-section-label", new LocatorLocatorOptions { HasText = "Recording" })).ToHaveCountAsync(1);
        var sound = call.Locator(".tool-call-images audio.attachment-sound");
        await Assertions.Expect(sound).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        var seconds = 0d;
        await Eventually.Until(async () =>
        {
            seconds = await sound.EvaluateAsync<double>("a => a.readyState >= 1 ? a.duration : 0");
            return seconds > 0;
        }, "the recording's metadata loads in the browser");
        seconds.ShouldBe(3, tolerance: 0.5);
    }
}