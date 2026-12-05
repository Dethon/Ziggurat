using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A PDF the model reads is counted in the agent's container (its image's qpdf) and sent whole after the
// round's tool results; the chat keeps the same file in the call that read it, as a document to open —
// live, and again after a reload.
[Collection(WebChatE2ECollections.Attachments)]
[Trait("Category", "E2E")]
public class ReadDocumentE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task AReadPdf_ReachesTheModelAsAFile_AndSitsInItsCall_LiveAndAfterAReload()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var path = $"/vault/papers-{tag}/lease.pdf";
        await fixture.PutVaultFileAsync($"papers-{tag}/lease.pdf", TestDocuments.Pdf(TestDocuments.Pages(2)));
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        await ClickThroughApprovalsAsync(page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = "Reader Agent" }));
        var topic = $"Lease {tag}";

        try
        {
            await SendAsync(page, $"{topic}: You MUST call a tool now. Use your file_read tool on {path}. Then reply with the word READ{tag}.");
            await Assertions.Expect(page.Locator(".chat-message.assistant").Last)
                .ToContainTextAsync($"READ{tag}", new LocatorAssertionsToContainTextOptions { Timeout = 120_000 });
            await IdleAsync(page);

            // The fake model counts the documents it was sent after the read: one, out of the result.
            var said = (await Conversation(page)).Last();
            if (!said.StartsWith($"assistant: READ{tag} read 1", StringComparison.Ordinal))
            {
                var group = page.Locator(".turn-activity").Last;
                await group.Locator(".activity-header").ClickAsync();
                await group.Locator(".tool-call-header").ClickAsync();
                var log = string.Join("\n", (await fixture.AgentLogAsync())
                    .Where(l => l.Contains("PDF", StringComparison.OrdinalIgnoreCase)).TakeLast(20));
                throw new Xunit.Sdk.XunitException($"The model was not sent the PDF: {said}\n{await group.InnerTextAsync()}\n{log}");
            }
            await KeepsTheDocumentAsync(page);

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await DismissApprovalOverlayAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            await UserMessage(page, topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
            await KeepsTheDocumentAsync(page);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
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