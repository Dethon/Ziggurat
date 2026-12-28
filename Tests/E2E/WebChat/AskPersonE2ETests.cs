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
    // were offered; in between, a page loaded again while the question waits still draws its card. In a
    // third the turn is stopped while its question waits, after a tool that finished, and in a fourth
    // while its first call waits to be allowed: cut off before a word, each is carried on by Continue's
    // name in the composer.
    [SkippableFact]
    public async Task AQuestionTheModelAsks_IsACardAnsweredByAChoiceOrInWords_TheTurnGoesOnWithTheAnswer_AndStoppedAtItsQuestionItIsCarriedOn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        await StandingPage.RunAsync(fixture, async page =>
        {
            var card = page.Locator("[data-testid=question-card]");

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

            // Opened on the person's other device while it waits: the card is drawn from what the topic still
            // waits on, and answered there it is gone from both.
            var other = await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic);
            var there = other.Locator("[data-testid=question-card]");
            await Assertions.Expect(there.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"How many jars {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });

            var own = there.Locator("[data-testid=question-card-input]");
            await own.FillAsync($"Nine of them {tag}");
            await Assertions.Expect(own).ToHaveValueAsync($"Nine of them {tag}");
            await ClickThroughApprovalsAsync(other, there.Locator("[data-testid=question-card-send]"));

            await Assertions.Expect(there).ToHaveCountAsync(0);
            await Assertions.Expect(card).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync($"You answered: Nine of them {tag}", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);

            await AssertATurnStoppedAtItsQuestionIsCarriedOnAsync(page, tag);
            await AssertATurnStoppedAtItsFirstCallIsCarriedOnAsync(page, tag);
        });
    }

    // A turn stopped while it worked said no word to be cut off: the calls that finished are kept.
    // Continue is offered on its row and by name in the composer, adds nobody's
    // message, and sends the conversation as it stood: no tool is run again, and the model goes on from
    // the last answer it got.
    private static async Task AssertATurnStoppedAtItsQuestionIsCarriedOnAsync(IPage page, string tag)
    {
        var card = page.Locator("[data-testid=question-card]");
        var asked = card.Locator("[data-testid=question-card-text]");
        await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
        await HoldOnAnApprovalAsync(
            page,
            $"Pantry {tag}: IMPORTANT: You MUST call a tool right now. Use your file search/glob tool to find all files with pattern **/*. "
            + $"After the tool is called you MUST ask the person 'Go on {tag}?' offering 'Yes {tag}', 'No {tag}'.");
        await page.Locator(".btn-approve").ClickAsync();
        await Assertions.Expect(asked).ToHaveTextAsync($"Go on {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });

        await ClickThroughApprovalsAsync(page, page.Locator("[data-testid=composer-cancel]"));
        await IdleAsync(page);
        await Assertions.Expect(card).ToHaveCountAsync(0);

        // A reply with no answer is its group alone, its menu under it. Named once the page has read
        // the stored turn; the menu then offers to carry it on.
        await Assertions.Expect(page.Locator(".turn-activity .activity-badge")).ToHaveTextAsync("Interrupted");
        var actions = page.Locator(".activity-footer").Last
            .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" });
        await Assertions.Expect(actions).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await ClickThroughApprovalsAsync(page, actions);
        await Assertions.Expect(page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = "Continue", Exact = true }))
            .ToBeVisibleAsync();
        await page.Locator(".message-actions-backdrop").ClickAsync();

        var field = page.Locator("textarea.chat-input");
        var options = page.Locator("[data-testid=command-menu] [role=option]");
        await field.FillAsync("/con");
        await Assertions.Expect(options).ToHaveCountAsync(1);
        await Assertions.Expect(options).ToContainTextAsync("/continue");
        await field.PressAsync("Enter");
        await Assertions.Expect(field).ToHaveValueAsync("/continue");
        await WebChatE2ETests.SendAsync(field);

        // The stop answered the question for nobody: its call ended with the turn, which kept nothing
        // of it. Carried on with no word of anybody's, the model goes on from the last answer it has
        // and asks again. Told to continue a reply, it would not have.
        await Assertions.Expect(asked).ToHaveTextAsync($"Go on {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });
        await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = "Yes" }));
        await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
            .ToHaveTextAsync($"You answered: Yes {tag}", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });

        await IdleAsync(page);
        await Assertions.Expect(card).ToHaveCountAsync(0);

        await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("#app .messages-area")).Not.ToContainTextAsync("/continue");
        await Assertions.Expect(page.Locator(".chat-message.assistant")).ToHaveCountAsync(1);
    }

    // Stopped while its first call waits to be allowed, the turn kept nothing: the stop allowed and
    // refused nothing for anybody, so it is cut off at the person's own message. Continue's word is
    // offered, adds nobody's message, and the turn asks to be allowed again, then goes on to its
    // question and the answer.
    private static async Task AssertATurnStoppedAtItsFirstCallIsCarriedOnAsync(IPage page, string tag)
    {
        var card = page.Locator("[data-testid=question-card]");
        var asked = card.Locator("[data-testid=question-card-text]");
        var modal = page.Locator(".approval-modal");
        await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
        await HoldOnAnApprovalAsync(
            page,
            $"Larder {tag}: IMPORTANT: You MUST call a tool right now. Use your file search/glob tool to find all files with pattern **/*. "
            + $"After the tool is called you MUST ask the person 'Stock up {tag}?' offering 'Yes {tag}', 'No {tag}'.");

        // Dispatched: the approval's overlay is over the button, and answering it is not the stop.
        await page.Locator("[data-testid=composer-cancel]").DispatchEventAsync("click");
        await IdleAsync(page);
        await Assertions.Expect(modal).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        // Offered once the page has read the stored turn.
        var field = page.Locator("textarea.chat-input");
        var options = page.Locator("[data-testid=command-menu] [role=option]");
        await field.FillAsync("/con");
        await Assertions.Expect(options).ToContainTextAsync("/continue", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
        await field.PressAsync("Enter");
        await Assertions.Expect(field).ToHaveValueAsync("/continue");
        await WebChatE2ETests.SendAsync(field);

        await Assertions.Expect(modal).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 90_000 });
        await page.Locator(".btn-approve").ClickAsync();
        await Assertions.Expect(asked).ToHaveTextAsync($"Stock up {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });
        await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = "Yes" }));
        await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
            .ToHaveTextAsync($"You answered: Yes {tag}", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });
        await IdleAsync(page);

        await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("#app .messages-area")).Not.ToContainTextAsync("/continue");
    }

    // A question waits for somebody who went to another conversation: that topic's row is marked for them, on
    // a device that heard nothing of it too, until they open it there and see its card.
    [SkippableFact]
    public async Task AQuestionWaitingInAnotherTopic_MarksItsRow_AlsoOnAnotherDevice_UntilItIsOpened()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        await StandingPage.RunAsync(fixture, async page =>
        {
            var card = page.Locator("[data-testid=question-card]");
            var waiting = $"Bread {tag}";
            var other = $"Oven {tag}";
            var mark = page.Locator(".topic-item", new PageLocatorOptions { HasText = waiting }).Locator("[data-testid=topic-question-mark]");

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

            var there = await StandingPage.OnTheirOtherDeviceAsync(fixture, page, other);
            var markThere = there.Locator(".topic-item", new PageLocatorOptions { HasText = waiting }).Locator("[data-testid=topic-question-mark]");
            await Assertions.Expect(markThere.First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
            await OpenTopicPastTheOverlayAsync(there, waiting);
            await Assertions.Expect(there.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"Which flour {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });
            await Assertions.Expect(markThere).ToHaveCountAsync(0);

            await Assertions.Expect(mark.First).ToBeVisibleAsync();
            await OpenTopicPastTheOverlayAsync(page, waiting);
            await Assertions.Expect(card.Locator("[data-testid=question-card-text]"))
                .ToHaveTextAsync($"Which flour {tag}?", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });
            await Assertions.Expect(mark).ToHaveCountAsync(0);
            await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = "Rye" }));
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync("You answered: Rye", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);
        });
    }
}