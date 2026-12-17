using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A persistent turn grown past its size is asked for its conversation's summary between two rounds of
// tools and carries on from it. The page said nothing of it: the reply stood still for as long as the
// summary took, and then went on as one group. It is a line of its own now, between the group of what
// the reply did before the summary and the group of what it has done since, while the reply streams
// and when the conversation is read again.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class TurnActivitySummarisedE2ETests(WebChatE2EFixture fixture)
{
    private const string Model = "Gemini 3.1 Flash Lite";

    // Past the stack's summary size (4,000 tokens) by itself, whatever the agent's instructions weigh:
    // some 7,000 tokens of words that ask for nothing.
    private static readonly string _weight = string.Concat(Enumerable.Repeat("pebble ", 4_000));

    [SkippableFact]
    public async Task AReplyItsConversationWasSummarisedUnder_IsSplitByALineThere_LiveAndReadAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var topic = $"Summarised {tag}";

        try
        {
            await PickPersistentAsync(page);
            await HoldOnAnApprovalAsync(page, $"{topic}: {ToolDemand} {_weight}");
            await page.Locator(".btn-approve").ClickAsync();

            // The round answered and the summary was written: the turn reads the conversation through it,
            // which no longer holds the round, and is at its tool again, held on that call's approval.
            var line = page.Locator(".compaction-divider");
            try
            {
                await Assertions.Expect(line.Locator(".compaction-title"))
                    .ToHaveTextAsync("Conversation summarised", new LocatorAssertionsToHaveTextOptions { Timeout = 90_000 });
            }
            catch (PlaywrightException ex)
            {
                // Whether the agent asked for a summary at all, and why none was kept, is in its own log
                // and in what its model was sent, alone.
                var said = (await fixture.AgentLogAsync())
                    .Where(entry => entry.Contains("summarised", StringComparison.OrdinalIgnoreCase)).TakeLast(10)
                    .Select(entry => entry.Length > 600 ? entry[..600] : entry);
                var sent = fixture.ModelRequests
                    .Where(request => request.Body.ToJsonString().Contains(tag, StringComparison.Ordinal)).TakeLast(6)
                    .Select(request =>
                        $"reasoning={request.Body["reasoning"]?.ToJsonString()} tool_choice={request.Body["tool_choice"]?.ToJsonString()} items="
                        + string.Join(",", (request.Body["input"] as System.Text.Json.Nodes.JsonArray ?? []).Select(item => item?["type"] ?? item?["role"])));
                throw new ShouldAssertException(
                    $"No line for the summary was drawn.\nWhat the agent said of one:\n{string.Join("\n", said)}\nWhat its model was sent:\n{string.Join("\n", sent)}\n{ex.Message.Split('\n')[0]}", ex);
            }
            await Assertions.Expect(line.Locator(".compaction-tokens")).ToHaveTextAsync(new Regex(@"^\S+ → \S+ tokens$"));
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title"))
                .ToContainTextAsync("Running", new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            (await DrawnAfterAsync(page, topic)).ShouldBe(["activity: Used 1 tool", "summarised", "activity: Running fs_glob…"]);

            await page.Locator(".approval-modal").WaitForAsync(new LocatorWaitForOptions { Timeout = 90_000 });
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            string[] kept = ["activity: Used 1 tool", "summarised", "activity: Used 1 tool", "assistant: Done"];
            (await DrawnAfterAsync(page, topic)).ShouldBe(kept);

            await ReloadWebChatAsync(page);
            await DismissApprovalOverlayAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            await UserMessage(page, topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });

            (await DrawnAfterAsync(page, topic)).ShouldBe(kept);
            await Assertions.Expect(line.Locator(".compaction-tokens")).ToHaveTextAsync(new Regex(@"^\S+ → \S+ tokens$"));
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    private static async Task PickPersistentAsync(IPage page)
    {
        const string chip = ".header .agent-config-trigger";
        await ClickThroughApprovalsAsync(page, page.Locator(chip));
        await page.Locator(".header .agent-config-combo-trigger").ClickAsync();
        await page.Locator(".header .agent-config-item-name")
            .GetByText(Model, new LocatorGetByTextOptions { Exact = true }).First.ClickAsync();
        await Assertions.Expect(page.Locator(".header .agent-config-select option").Last)
            .ToHaveTextAsync("persistent", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
        await page.Locator(".header .agent-config-select").SelectOptionAsync("persistent");
        await Assertions.Expect(page.Locator(chip).Locator(".agent-config-summary"))
            .ToHaveTextAsync($"{Model} · persistent", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
        await page.Locator(chip).ClickAsync();
        await Assertions.Expect(page.Locator(".header .agent-config-menu"))
            .ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 30_000 });
    }

    // What the page draws under the person's message, top to bottom: each group by its title, the line a
    // summary was written at, and the answer by its words.
    private static async Task<string[]> DrawnAfterAsync(IPage page, string topic)
    {
        var drawn = await page.Locator(".messages-area").Locator(".chat-message, .turn-activity, .compaction-divider")
            .EvaluateAllAsync<string[]>(
                """
                nodes => nodes.map(n => n.classList.contains('compaction-divider') ? 'summarised'
                    : n.classList.contains('turn-activity') ? 'activity: ' + (n.querySelector('.activity-title')?.innerText ?? '').trim()
                    : (n.classList.contains('user') ? 'user: ' : 'assistant: ')
                        + (n.querySelector('.message-content')?.innerText ?? '').trim())
                """);
        var asked = Array.FindLastIndex(drawn, said => said.StartsWith("user:") && said.Contains($"{topic}:"));
        return drawn[(asked + 1)..];
    }
}