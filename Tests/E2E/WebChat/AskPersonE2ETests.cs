using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The model's own question for the turn's person (domain__person__ask), through the real stack: the
// agent asks it of the chat client's channel, the hub writes its card on the topic's stream, and the
// person's answer is the call's result, which the turn goes on with.
[Collection(WebChatE2ECollections.DictationLong)]
[Trait("Category", "E2E")]
public class AskPersonE2ETests(WebChatE2EFixture fixture)
{
    // Answered by a choice, then in a second conversation in words of the person's own though choices
    // were offered; in between, a page loaded again while the question waits still draws its card.
    [SkippableFact]
    public async Task AQuestionTheModelAsks_IsACardAnsweredByAChoiceOrInWords_AndTheTurnGoesOnWithTheAnswer()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var card = page.Locator("[data-testid=question-card]");

        try
        {
            await SendAsync(page, $"Jam {tag}: You MUST ask the person 'Which jam {tag}?' offering 'Plum {tag}', 'Fig {tag}'.");
            await Assertions.Expect(card.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"Which jam {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });
            await Assertions.Expect(card.Locator("[data-testid=question-card-choice]"))
                .ToHaveTextAsync([$"Plum {tag}", $"Fig {tag}"]);
            await Assertions.Expect(card.Locator("[data-testid=question-card-input]")).ToBeVisibleAsync();

            await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = "Fig" }));

            await Assertions.Expect(card).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync($"You answered: Fig {tag}", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);

            await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
            var topic = $"Jars {tag}";
            await SendAsync(page, $"{topic}: You MUST ask the person 'How many jars {tag}?' offering 'Six', 'Twelve'.");
            await Assertions.Expect(card.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"How many jars {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });

            // Loaded again while it waits: the card is drawn from what the topic still waits on.
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await OpenTopicPastTheOverlayAsync(page, topic);
            await Assertions.Expect(card.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"How many jars {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });

            var own = card.Locator("[data-testid=question-card-input]");
            await own.FillAsync($"Nine of them {tag}");
            await Assertions.Expect(own).ToHaveValueAsync($"Nine of them {tag}");
            await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-send]"));

            await Assertions.Expect(card).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync($"You answered: Nine of them {tag}", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // A question waits for somebody who went to another conversation: that topic's row is marked for
    // them, still after the page is loaded again in the other one, until they open it and see its card.
    [SkippableFact]
    public async Task AQuestionWaitingInAnotherTopic_MarksItsRow_LiveAndAfterAReload_UntilItIsOpened()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var card = page.Locator("[data-testid=question-card]");
        var waiting = $"Bread {tag}";
        var other = $"Oven {tag}";
        var mark = page.Locator(".topic-item", new PageLocatorOptions { HasText = waiting }).Locator("[data-testid=topic-question-mark]");

        try
        {
            await SendAsync(page, $"{waiting}: You MUST ask the person 'Which flour {tag}?' offering 'Rye', 'Spelt'.");
            await Assertions.Expect(card.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"Which flour {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });
            await Assertions.Expect(mark).ToHaveCountAsync(0);

            await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
            await Assertions.Expect(mark.First).ToBeVisibleAsync();

            // On a phone the list is a closed sheet: its bar carries the mark while the row is out of sight.
            await page.SetViewportSizeAsync(390, 844);
            await Assertions.Expect(page.Locator("[data-testid=peek-question-mark]")).ToBeVisibleAsync();
            await page.SetViewportSizeAsync(1280, 900);

            await SendAsync(page, $"{other}: You MUST ask the person 'How hot {tag}?' offering 'Low', 'High'.");
            await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = "High" }));
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync("You answered: High", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await OpenTopicPastTheOverlayAsync(page, other);
            await Assertions.Expect(mark.First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });

            await OpenTopicPastTheOverlayAsync(page, waiting);
            await Assertions.Expect(card.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"Which flour {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });
            await Assertions.Expect(mark).ToHaveCountAsync(0);
            await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = "Rye" }));
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync("You answered: Rye", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }
}