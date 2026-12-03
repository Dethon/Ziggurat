using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// Stop ends the reply and runs nothing queued behind it: two members of a shared topic each queue a
// message, one stops, and each finds their own words back in their own composer — the reply held open on
// its owner's tool approval so it is still running while they queue.
[Collection(WebChatE2ECollections.Queue)]
[Trait("Category", "E2E")]
public class StopReturnsQueueE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task TwoMembersQueueBehindAReply_OneStops_AndEachFindsTheirOwnWordsInTheirComposer()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var ana = await fixture.CreatePageSignedInAsync((await fixture.PersonAsync($"Ana {tag}", "member")).Session);
        await using var carlosContext = await ContextOfAsync(
            ana, (await fixture.PersonAsync($"Carlos {tag}", "member")).Session, fixture.WebChatUrl);
        var anaWords = $"Reply with only the word ALPHA{tag}. Do not call any tools.";
        var carlosWords = $"Reply with only the word CHARLIE{tag}. Do not call any tools.";

        await GotoWebChatAsync(ana, fixture.WebChatUrl);
        await SelectAgentAsync(ana);
        var topic = $"Stop {tag}";
        var carlos = await carlosContext.NewPageAsync();

        try
        {
            await HoldOnAnApprovalAsync(ana, $"{topic}: {ToolDemand}");

            // Shared while its reply waits on the approval, whose overlay covers the header: the press is
            // dispatched on the toggle itself.
            var share = ana.Locator("[title*='tap to share']").First;
            await share.DispatchEventAsync("click");
            await Assertions.Expect(ana.Locator("[title*='tap to make it yours alone']"))
                .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

            await GotoWebChatAsync(carlos, fixture.WebChatUrl);
            await SelectAgentAsync(carlos);
            await OpenTopicPastTheOverlayAsync(carlos, topic);

            // Carlos's page has heard the reply start, so his send queues rather than opening a turn.
            await Assertions.Expect(carlos.Locator("[data-testid=composer-cancel]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
            await SendAsync(carlos, carlosWords);
            await SendAsync(ana, anaWords);
            foreach (var page in new[] { ana, carlos })
            {
                await Assertions.Expect(page.Locator("[data-testid=queue-chip]"))
                    .ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
            }

            // Sent, so the composers are empty: whatever is in them after the stop came back from it.
            await Assertions.Expect(ana.Locator("textarea.chat-input")).ToHaveValueAsync("");
            await Assertions.Expect(carlos.Locator("textarea.chat-input")).ToHaveValueAsync("");

            // The approval's overlay covers the composer, so the press is dispatched on Stop itself.
            await ana.Locator("[data-testid=composer-cancel]").DispatchEventAsync("click");

            await Assertions.Expect(ana.Locator("textarea.chat-input"))
                .ToHaveValueAsync(new Regex(Regex.Escape(anaWords)), new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 });
            await Assertions.Expect(carlos.Locator("textarea.chat-input"))
                .ToHaveValueAsync(new Regex(Regex.Escape(carlosWords)), new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 });
            await Assertions.Expect(ana.Locator("textarea.chat-input")).Not.ToHaveValueAsync(new Regex($"CHARLIE{tag}"));
            await Assertions.Expect(carlos.Locator("textarea.chat-input")).Not.ToHaveValueAsync(new Regex($"ALPHA{tag}"));

            // Nothing ran after the stop: no further turn starts, neither message is drawn, and a fresh
            // load of the conversation holds neither. A queued turn starting would be written on the
            // stream, so drawn and Stop shown on both pages, the moment it was dispatched; the absence
            // is bought with the suite's settle, as every other "and nothing further" is.
            await IdleAsync(ana);
            await IdleAsync(carlos);
            await Eventually.Settle();
            foreach (var page in new[] { ana, carlos })
            {
                await Assertions.Expect(page.Locator("[data-testid=queue-chip]")).ToHaveCountAsync(0);
                await Assertions.Expect(page.Locator("[data-testid=composer-cancel]")).ToBeHiddenAsync();
                await Assertions.Expect(UserMessage(page, $"ALPHA{tag}")).ToHaveCountAsync(0);
                await Assertions.Expect(UserMessage(page, $"CHARLIE{tag}")).ToHaveCountAsync(0);
            }

            // A fresh load reads what was stored, once, and the stopped turn is stored only when the
            // agent's turn has unwound — after the stop answered, and later still behind a held
            // approval — with nothing on the page told when. So the conversation is loaded afresh until
            // the stopped message is in it, and then asked what else is.
            var fresh = await FreshlyLoadedWithAsync(carlosContext, topic, $"{topic}: IMPORTANT");
            await Assertions.Expect(UserMessage(fresh, $"ALPHA{tag}")).ToHaveCountAsync(0);
            await Assertions.Expect(UserMessage(fresh, $"CHARLIE{tag}")).ToHaveCountAsync(0);
        }
        finally
        {
            await DrainPendingApprovalsAsync(ana);
        }
    }

    private async Task<IPage> FreshlyLoadedWithAsync(IBrowserContext context, string topic, string words)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        var page = await context.NewPageAsync();
        while (true)
        {
            await GotoWebChatAsync(page, fixture.WebChatUrl);
            await SelectAgentAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            try
            {
                await UserMessage(page, words).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
                return page;
            }
            catch (TimeoutException) when (DateTime.UtcNow < deadline)
            {
                // Loaded before the turn was stored: load it again.
            }
            catch (TimeoutException e)
            {
                // Never kept: what the store holds for the conversation says which of the keep's refusals
                // it met — the line moved on, the turn handed back, or a turn still in flight.
                var dump = new System.Text.StringBuilder();
                foreach (var key in (await fixture.RedisAsync("--scan", "--pattern", "topic@*")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var record = await fixture.RedisAsync("GET", key);
                    if (!record.Contains(topic))
                    {
                        continue;
                    }

                    dump.AppendLine($"TOPIC {record}");
                    var chat = System.Text.RegularExpressions.Regex.Match(record, "\"ChatId\":(\\d+)").Groups[1].Value;
                    // Every key of the chat, not only this thread's: a turn kept or marked under another thread shows there.
                    foreach (var k in (await fixture.RedisAsync("--scan", "--pattern", $"*{chat}*")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var type = (await fixture.RedisAsync("TYPE", k)).Trim();
                        var v = type switch { "list" => await fixture.RedisAsync("LRANGE", k, "0", "-1"), "string" => await fixture.RedisAsync("GET", k), "hash" => await fixture.RedisAsync("HGETALL", k), _ => type };
                        dump.AppendLine($"KEY {k} ({type}) TTL {(await fixture.RedisAsync("PTTL", k)).Trim()}\n{(v.Length > 3000 ? v[..3000] : v)}");
                    }
                }
                // Kept under some other conversation's key (a session that fell back to a key of its own): any
                // line whose last messages hold these words, and every turn still marked running.
                foreach (var k in (await fixture.RedisAsync("--scan", "--pattern", "agent-key:*")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if ((await fixture.RedisAsync("TYPE", k)).Trim() == "list"
                        && await fixture.RedisAsync("LRANGE", k, "-4", "-1") is var tail && tail.Contains(words))
                    {
                        dump.AppendLine($"ALSO UNDER {k}");
                    }
                }

                dump.AppendLine($"RUNNING {(await fixture.RedisAsync("--scan", "--pattern", "agent-turn:*")).Replace('\n', ' ')}");
                var held = dump.ToString();
                // And what the agent and the channel said of it: whatever names the conversation, its topic or a
                // stop, and every warning or failure but the fake model's refusals of judgments, which are many.
                var names = new[] { "\"ThreadId\":(\\d+)", "\"ChatId\":(\\d+)", "\"TopicId\":\"(\\w+)\"" }
                    .Select(pattern => System.Text.RegularExpressions.Regex.Match(held, pattern).Groups[1].Value)
                    .Where(name => name.Length > 0)
                    .ToList();
                // A turn's Debug trace counts for this conversation's alone: every turn's end says "cancelled".
                bool Telling(string entry) =>
                    entry.StartsWith("dbug", StringComparison.Ordinal)
                        ? names.Any(name => entry.Contains(name, StringComparison.Ordinal))
                        : !entry.Contains("for a judgment", StringComparison.Ordinal)
                    && (entry.StartsWith("warn", StringComparison.Ordinal) || entry.StartsWith("fail", StringComparison.Ordinal)
                        || entry.Contains("ancel", StringComparison.Ordinal) || entry.Contains("Stop", StringComparison.Ordinal) || entry.Contains("stopp", StringComparison.Ordinal)
                        || names.Any(name => entry.Contains(name, StringComparison.Ordinal)));
                var log = new[]
                {
                    held,
                    "AGENT:", string.Join("\n", (await fixture.AgentLogAsync()).Where(Telling).TakeLast(60)),
                    "CHANNEL:", string.Join("\n", (await fixture.ChannelLogAsync()).Where(Telling).TakeLast(60))
                };
                throw new TimeoutException(
                    $"The stopped turn was never kept ({words}). The store holds:\n{string.Join('\n', log)}", e);
            }
        }
    }
}