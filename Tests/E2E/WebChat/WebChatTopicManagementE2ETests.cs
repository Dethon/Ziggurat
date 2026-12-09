using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

[Collection(WebChatE2ECollections.Topics)]
[Trait("Category", "E2E")]
public class WebChatTopicManagementE2ETests(WebChatE2EFixture fixture)
{
    // Two conversations, and what a person does with them from the sidebar and the address bar. The stack
    // serves one row a page, so after a reload the older is only reachable if the sidebar asks for the page
    // below its cursor (real-browser scroll with rows reordering underneath is what a fake cannot
    // reproduce). Selected, it loads its messages. A finished reply's notification, tapped, opens the app
    // at its space with the conversation in the address (push-handler.js): the window is made to forget the
    // conversation it had open, and the address names the other, so the one on screen after the load is the
    // address's doing; the address is cleaned after. It names the newer, since a conversation the first list
    // does not hold opens nothing (OpenTopicEffect). Deleted, a conversation leaves the sidebar.
    [SkippableFact]
    public async Task TheSidebarPagesToAnOlderConversation_SelectingItLoadsIt_AnAddressNamingTheOtherOpensIt_AndDeletingItRemovesIt()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);

        // A conversation outlives the run that made it, and the user this test is handed comes off a
        // counter that restarts every run — so a later run can be shown the rows an earlier one left
        // behind under the same name. Two rows reading "Topic one" is a strict-mode violation, which
        // fails outright rather than waiting, and it fails on the run that collided rather than the
        // one that seeded it.
        var tag = Guid.NewGuid().ToString("N")[..4];

        var chatInput = page.Locator("textarea.chat-input");
        await chatInput.FillAsync($"Topic one {tag} message for E2E — answer in one short sentence.");
        await WebChatE2ETests.SendAsync(chatInput);
        await page.Locator(".message-content").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });

        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(".hearth-new:visible"));
        await Assertions.Expect(chatInput).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 5_000 });
        await chatInput.FillAsync($"Topic two {tag} message for E2E — answer in one short sentence.");
        await WebChatE2ETests.SendAsync(chatInput);
        await page.Locator(".message-content").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });

        // The rows reorder under every streamed chunk (LastMessageAt is their key), and a scroll or a
        // click aimed at a moving list lands wherever the list happens to be.
        await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);

        // The reload is the point: it is the only way to see what one page of the sidebar actually
        // holds, because both conversations were created in this client and are held whether they were
        // paged to or not.
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);

        // Which is newer is the server's word, read off the first page: under load the first conversation's
        // reply can land after the second's turn began, and the address must name one the first page holds.
        var firstRow = page.Locator(".topic-item", new PageLocatorOptions { HasText = tag }).First;
        await firstRow.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        var (newerName, olderName) = (await firstRow.TextContentAsync())!.Contains($"Topic one {tag}")
            ? ($"Topic one {tag}", $"Topic two {tag}")
            : ($"Topic two {tag}", $"Topic one {tag}");

        await page.EvaluateAsync(
            "() => { const r = document.querySelector('.hearth-rows'); if (r) r.scrollTop = r.scrollHeight; }");
        var older = page.Locator(".topic-item", new PageLocatorOptions { HasText = olderName });
        await older.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });

        // .First, because the agent often quotes the message back and then two bubbles carry the
        // text — a strict-mode violation, which fails outright instead of waiting.
        //
        // A row can still move under a late approval or a resumed stream, and a miss is silent,
        // so the click is retried when the messages didn't switch.
        var olderContent = page
            .Locator(".message-content", new PageLocatorOptions { HasText = $"{olderName} message for E2E" }).First;
        for (var attempt = 0; ; attempt++)
        {
            await WebChatE2ETests.ClickThroughApprovalsAsync(page, older);
            try
            {
                await olderContent.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
                break;
            }
            catch (TimeoutException) when (attempt < 2)
            {
            }
        }

        // The household's first space, whichever the stack made it; its page is where a push leads. The
        // newer's id is read off the window's memory while it is open, then the memory is forgotten.
        var slug = await page.EvaluateAsync<string>("() => location.pathname.split('/').filter(Boolean)[0] || 'default'");
        var newer = page.Locator(".topic-item", new PageLocatorOptions { HasText = newerName });
        var newerContent = page
            .Locator(".message-content", new PageLocatorOptions { HasText = $"{newerName} message for E2E" }).First;
        var olderId = await (await page.WaitForFunctionAsync($"() => sessionStorage.getItem('openTopic:{slug}')"))
            .JsonValueAsync<string>();
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, newer);
        await newerContent.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        var topicId = await page.WaitForFunctionAsync(
            $"() => {{ const id = sessionStorage.getItem('openTopic:{slug}'); return id && id !== '{olderId}' ? id : null; }}");
        var agentId = await page.Locator(".agent-seg.on:visible").First.GetAttributeAsync("data-agent-id");
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, older);
        await olderContent.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        await page.EvaluateAsync($"() => sessionStorage.removeItem('openTopic:{slug}')");

        await WebChatE2ETests.GotoWebChatAsync(page,
            $"{new Uri(page.Url).GetLeftPart(UriPartial.Authority)}/{slug}?agent={Uri.EscapeDataString(agentId!)}&topic={Uri.EscapeDataString(await topicId.JsonValueAsync<string>())}");
        await newerContent.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        await page.WaitForFunctionAsync("() => !location.search.includes('topic=')");

        await DeleteAsync(page, page.Locator(".topic-item", new PageLocatorOptions { HasText = newerName }));
    }

    // From the row's actions, past any overlay a sibling's approval raises.
    //
    // A row renders the button that opens its actions or the actions and never both, so an attempt has to
    // ask which state the row is in rather than assume it is back where the last attempt started. Retrying
    // both clicks together looks equivalent and is not: the first click has already opened the row's
    // actions, so every later attempt waited out its timeout on a button that cannot come back, and one
    // intercepted confirm click failed the test three attempts later for the wrong reason.
    private static async Task DeleteAsync(IPage page, ILocator row)
    {
        var confirmDelete = row.Locator(".confirm-delete-btn");
        for (var attempt = 0; ; attempt++)
        {
            await WebChatE2ETests.DismissApprovalOverlayAsync(page);
            try
            {
                if (await confirmDelete.CountAsync() == 0)
                {
                    await row.Locator(".topic-actions-btn").ClickAsync(new LocatorClickOptions { Timeout = 5_000 });
                }

                await confirmDelete.ClickAsync(new LocatorClickOptions { Timeout = 5_000 });
                break;
            }
            catch (TimeoutException) when (attempt < 2)
            {
                // Overlay re-armed between dismissal and a click; loop to dismiss and retry.
            }
        }

        await Assertions.Expect(row).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10_000 });
    }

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

    // On a phone the title shows in the top bar, and that is where it is renamed: tap it, type over it,
    // press Enter; the conversation list is the proof the new name stuck. The row's actions are tapped
    // inside the sheet: neither tap opens the conversation under it, which would drop the sheet, and the
    // three buttons leave the name its room.
    [SkippableFact]
    public async Task OnAPhone_AConversationIsRenamedFromTheHeader_AndArchivedInTwoTapsInTheOpenSheet()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, session) = await fixture.PersonAsync($"Phone archiver {tag}", "member");
        var page = await fixture.CreatePageSignedInAsync(session, isMobile: true);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);
        var row = await StartAndSettleAsync(page, tag);

        // Renaming while the reply is still streaming races the read-marker save over the same topic key;
        // the reply is settled above.
        var renamedTo = $"Archive {tag} renamed in E2E";
        var headerName = page.Locator(".header-conversation-name");
        await Assertions.Expect(headerName).ToBeVisibleAsync(_shown);
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, headerName);
        var editor = page.Locator(".header-conversation-edit");
        await Assertions.Expect(editor).ToBeFocusedAsync(new LocatorAssertionsToBeFocusedOptions { Timeout = 5_000 });
        await editor.FillAsync(renamedTo);
        await editor.PressAsync("Enter");
        await Assertions.Expect(headerName).ToHaveTextAsync(renamedTo, new LocatorAssertionsToHaveTextOptions { Timeout = 10_000 });

        await page.Locator(".hearth-handle").TapAsync();
        await page.Locator(".hearth-handle").TapAsync();
        var sheet = page.Locator(".hearth.detent-full");
        await Assertions.Expect(sheet).ToBeVisibleAsync(_shown);
        await Assertions.Expect(row).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(renamedTo), new LocatorAssertionsToHaveTextOptions { Timeout = 10_000 });

        await row.GetByLabel("Archive or delete conversation").TapAsync();
        var archive = row.GetByLabel("Archive conversation");
        await Assertions.Expect(archive).ToBeVisibleAsync(_shown);
        var name = (await row.Locator(".topic-name").BoundingBoxAsync()).ShouldNotBeNull();
        name.Width.ShouldBeGreaterThan(120);
        var cancel = (await row.GetByLabel("Cancel").BoundingBoxAsync()).ShouldNotBeNull();
        (cancel.X + cancel.Width).ShouldBeLessThanOrEqualTo(page.ViewportSize!.Width);

        await archive.TapAsync();

        await Assertions.Expect(row).ToBeHiddenAsync(_gone);
        await Assertions.Expect(sheet).ToBeVisibleAsync(_shown);
    }

    private static readonly LocatorAssertionsToBeHiddenOptions _gone = new() { Timeout = 30_000 };
    private static readonly LocatorAssertionsToBeVisibleOptions _shown = new() { Timeout = 30_000 };

    // Settled on the row's own preview of the reply, which the store writes as it keeps the turn: an
    // archive asked for between the reply's end and that write would be undone by it.
    private static async Task<ILocator> StartAndSettleAsync(IPage page, string tag)
    {
        var chatInput = page.Locator("textarea.chat-input");
        await chatInput.FillAsync($"Archive {tag} for E2E — answer in one short sentence.");
        await WebChatE2ETests.SendAsync(chatInput);
        await page.Locator(".chat-message.assistant .message-content").First
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
        await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);

        var row = page.Locator(".topic-item", new PageLocatorOptions { HasText = $"Archive {tag}" });
        await Assertions.Expect(row.Locator(".topic-preview")).Not.ToBeEmptyAsync(
            new LocatorAssertionsToBeEmptyOptions { Timeout = 30_000 });
        await Assertions.Expect(row.Locator(".topic-streaming-indicator")).ToHaveCountAsync(
            0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        return row;
    }
}