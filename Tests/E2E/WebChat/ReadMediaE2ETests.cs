using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// What the model reads that is no text (the reader agent reads the vault unasked) reaches it outside
// the tool's result, and the chat shows it in the call that read it, live and again after a reload:
//  - a video, made small in the agent's container (its image's ffmpeg), as a clip that plays, as a
//    picture the model read is shown;
//  - a recording, made a small MP3 there, as sound that plays;
//  - a PDF, whole and as it is, as a file to open.
//
// One page and one reload for the three, each in a conversation of its own (the fake model counts what
// a request carries, so a second read in one conversation would count the first's too): a page a kind
// was two first boots and two reloads more than the claim needs.
[Collection(WebChatE2ECollections.Attachments)]
[Trait("Category", "E2E")]
public class ReadMediaE2ETests(WebChatE2EFixture fixture)
{
    private sealed record Read(string Topic, string File, byte[] Content, string Word, string Counted, string Logged, Func<IPage, Task> ShownAsync);

    [SkippableFact]
    public async Task AReadVideoRecordingAndPdf_EachReachTheModelOutsideTheResult_AndSitInTheirCalls_LiveAndAfterAReload()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        // The PDF needs nothing of this machine; the clips need its ffmpeg to be made.
        Read[] reads =
        [
            new($"Lease {tag}", "lease.pdf", TestDocuments.Pdf(TestDocuments.Pages(2)), "READ", "read 1", "PDF", KeepsTheDocumentAsync),
            .. TestClips.Missing is null
                ? new Read[]
                {
                    new($"Video {tag}", "meal.mp4", await TestClips.WithSound(), "SEEN", "watched 1", "video", ShowsTheClipAsync),
                    new($"Recording {tag}", "note.m4a", await TestClips.Recording("m4a"), "HEARD", "heard 1", "recording", PlaysTheRecordingAsync)
                }
                : []
        ];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);

        try
        {
            foreach (var read in reads)
            {
                var path = $"read-{tag}/{read.File}";
                await fixture.PutVaultFileAsync(path, read.Content);
                await ClickThroughApprovalsAsync(page, page.Locator(".hearth-new:visible").First);
                await ClickThroughApprovalsAsync(page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = "Reader Agent" }));
                await SendAsync(page, $"{read.Topic}: You MUST call a tool now. Use your file_read tool on /vault/{path}. Then reply with the word {read.Word}{tag}.");
                await Assertions.Expect(page.Locator(".chat-message.assistant").Last)
                    .ToContainTextAsync($"{read.Word}{tag}", new LocatorAssertionsToContainTextOptions { Timeout = 120_000 });
                await IdleAsync(page);

                // The fake model counts what it was sent after the read: one, so it left the result.
                var said = (await Conversation(page)).Last();
                if (!said.StartsWith($"assistant: {read.Word}{tag} {read.Counted}", StringComparison.Ordinal))
                {
                    var group = page.Locator(".turn-activity").Last;
                    await group.Locator(".activity-header").ClickAsync();
                    await group.Locator(".tool-call-header").ClickAsync();
                    var log = string.Join("\n", (await fixture.AgentLogAsync())
                        .Where(l => l.Contains(read.Logged, StringComparison.OrdinalIgnoreCase)).TakeLast(20));
                    throw new Xunit.Sdk.XunitException($"The model was not sent the {read.Logged}: {said}\n{await group.InnerTextAsync()}\n{log}");
                }

                await read.ShownAsync(page);
            }

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            foreach (var read in reads)
            {
                await DismissApprovalOverlayAsync(page);
                await OpenTopicPastTheOverlayAsync(page, read.Topic);
                await UserMessage(page, read.Topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
                await read.ShownAsync(page);
            }
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }

        Skip.If(TestClips.Missing is not null, $"The PDF was read; the clips were not made: {TestClips.Missing}");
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

    // The group and the folded call say a document was read, and the opened call holds it as a file to
    // open, named as it is.
    private static async Task KeepsTheDocumentAsync(IPage page)
    {
        var group = page.Locator(".turn-activity").Last;
        await Assertions.Expect(group.Locator(".activity-pictures")).ToHaveAttributeAsync("title", "1 document");
        await group.Locator(".activity-header").ClickAsync();
        var call = group.Locator(".tool-call");
        await Assertions.Expect(call).ToHaveClassAsync(new Regex(@"\bdone\b"));
        await Assertions.Expect(call.Locator(".picture-badge")).ToHaveAttributeAsync("title", "1 document");
        // A document has no miniature: the badge draws its glyph and never fetches it as a picture.
        await Assertions.Expect(call.Locator(".picture-badge svg")).ToHaveCountAsync(1);
        await Assertions.Expect(call.Locator(".picture-badge img, .picture-badge video")).ToHaveCountAsync(0);
        await call.Locator(".tool-call-header").ClickAsync();
        await Assertions.Expect(call.Locator(".tool-section-label", new LocatorLocatorOptions { HasText = "Document" })).ToHaveCountAsync(1);
        await Assertions.Expect(call.Locator(".tool-call-images .attachment-chip .attachment-name"))
            .ToHaveTextAsync("lease.pdf", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
    }
}