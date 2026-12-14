using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A file the model shows the person (file_show), through the real stack: the agent reads it off the
// vault, hands the chat client's channel a copy as the call's answer goes out, and the reply draws it
// under its line without anything being opened, live and again after a reload.
[Collection(WebChatE2ECollections.Attachments)]
[Trait("Category", "E2E")]
public class ShowFileE2ETests(WebChatE2EFixture fixture)
{
    // A 1x1 PNG: the smallest picture a browser draws.
    private static readonly byte[] _pixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [SkippableFact]
    public async Task AFileTheModelShows_IsDrawnInTheReply_AsAFileOrAPicture_LiveAndAfterAReload()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        (string Topic, string File, byte[] Content, string Shown)[] files =
        [
            ($"Sums {tag}", $"sums-{tag}.csv", "a,b\n1,2\n"u8.ToArray(), ".attachment-chip .attachment-name"),
            ($"Dot {tag}", $"dot-{tag}.png", _pixel, ".attachment-thumbnail img")
        ];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);

        try
        {
            foreach (var file in files)
            {
                var path = $"show-{tag}/{file.File}";
                await fixture.PutVaultFileAsync(path, file.Content);
                await ClickThroughApprovalsAsync(page, page.Locator(".hearth-new:visible").First);
                await ClickThroughApprovalsAsync(page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = "Reader Agent" }));
                await SendAsync(page, $"{file.Topic}: You MUST call a tool now. Use your file_show tool on /vault/{path}. Then reply with the word SHOWN{tag}.");
                await Assertions.Expect(page.Locator(".chat-message.assistant").Last)
                    .ToContainTextAsync($"SHOWN{tag}", new LocatorAssertionsToContainTextOptions { Timeout = 120_000 });
                await IdleAsync(page);

                await IsShownAsync(page, file.File, file.Shown);
            }

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            foreach (var file in files)
            {
                await DismissApprovalOverlayAsync(page);
                await OpenTopicPastTheOverlayAsync(page, file.Topic);
                await UserMessage(page, file.Topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
                await IsShownAsync(page, file.File, file.Shown);
            }
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // Under the reply's line while its group is still folded, and no picture of the model's: the header
    // counts none.
    private static async Task IsShownAsync(IPage page, string fileName, string drawnAs)
    {
        var group = page.Locator(".turn-activity").Last;
        await Assertions.Expect(group.Locator(".activity-header")).ToHaveAttributeAsync("aria-expanded", "false");
        var shown = group.Locator($".activity-shown {drawnAs}");
        await Assertions.Expect(shown).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(shown).ToBeVisibleAsync();
        if (drawnAs.EndsWith("img", StringComparison.Ordinal))
        {
            await Assertions.Expect(shown).ToHaveAttributeAsync("alt", fileName);
            await Assertions.Expect(shown).ToHaveJSPropertyAsync("naturalWidth", 1);
        }
        else
        {
            await Assertions.Expect(shown).ToHaveTextAsync(fileName);
        }

        await Assertions.Expect(group.Locator(".activity-pictures")).ToHaveCountAsync(0);
    }
}