using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatTopicManagementE2ETests;

namespace Tests.E2E.WebChat;

// Archiving from the sidebar, out of WebChatTopicManagementE2ETests, whose three cases were a chain of
// over a minute under the full run.
[Collection(WebChatE2ECollections.DictationMicrophone)]
[Trait("Category", "E2E")]
public class WebChatTopicArchiveE2ETests(WebChatE2EFixture fixture)
{
    // Archived from its row, a conversation leaves the list and stays open; the archive lists it and
    // gives it back. Written in, it is back in every list as its turn starts: the person's other device,
    // which let its row go, shows it again with the reply.
    [SkippableFact]
    public async Task ArchiveTopic_MovesItToTheArchive_UntilItIsMovedBackOrWrittenIn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, session) = await fixture.PersonAsync($"Archiver {tag}", "member");
        var page = await fixture.CreatePageSignedInAsync(session);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);
        var row = await StartAndSettleAsync(page, tag);
        var said = page.Locator(".message-content", new PageLocatorOptions { HasText = $"Archive {tag} for E2E" }).First;
        var toggle = page.GetByLabel("Show archived conversations");

        await using var elsewhere = await page.Context.Browser!.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true,
            // As every page here that is not about the worker (WebChatE2EFixture.ContextOfAsync).
            ServiceWorkers = ServiceWorkerPolicy.Block,
            StorageState = await page.Context.StorageStateAsync()
        });
        var other = await elsewhere.NewPageAsync();
        await WebChatE2ETests.GotoWebChatAsync(other, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(other);
        var otherRow = other.Locator(".topic-item", new PageLocatorOptions { HasText = $"Archive {tag}" });
        await Assertions.Expect(otherRow).ToBeVisibleAsync(_shown);

        async Task chooseAsync(string action)
        {
            await row.HoverAsync();
            await WebChatE2ETests.ClickThroughApprovalsAsync(page, row.GetByLabel("Archive or delete conversation"));
            await WebChatE2ETests.ClickThroughApprovalsAsync(page, row.GetByLabel(action));
        }

        await chooseAsync("Archive conversation");
        await Assertions.Expect(row).ToBeHiddenAsync(_gone);
        await Assertions.Expect(otherRow).ToBeHiddenAsync(_gone);
        await Assertions.Expect(said).ToBeVisibleAsync(_shown);

        await WebChatE2ETests.ClickThroughApprovalsAsync(page, toggle);
        await Assertions.Expect(row).ToBeVisibleAsync(_shown);
        await chooseAsync("Move back to conversations");
        await Assertions.Expect(row).ToBeHiddenAsync(_gone);
        await Assertions.Expect(otherRow).ToBeVisibleAsync(_shown);

        await WebChatE2ETests.ClickThroughApprovalsAsync(page, toggle);
        await Assertions.Expect(row).ToBeVisibleAsync(_shown);
        await chooseAsync("Archive conversation");
        await Assertions.Expect(row).ToBeHiddenAsync(_gone);
        await Assertions.Expect(otherRow).ToBeHiddenAsync(_gone);

        var chatInput = page.Locator("textarea.chat-input");
        await chatInput.FillAsync($"One more thing {tag} — answer in one short sentence.");
        await WebChatE2ETests.SendAsync(chatInput);

        await Assertions.Expect(row).ToBeVisibleAsync(_shown);
        await Assertions.Expect(otherRow).ToBeVisibleAsync(_shown);
        await WebChatE2ETests.ClickThroughApprovalsAsync(other, otherRow);
        await Assertions.Expect(other.Locator(".chat-message.user", new PageLocatorOptions { HasText = $"One more thing {tag}" }))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }
}