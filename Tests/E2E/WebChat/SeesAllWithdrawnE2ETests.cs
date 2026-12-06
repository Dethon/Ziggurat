using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// A member granted every topic of the household had another person's private one open when the grant
// was withdrawn: the list lost it and the hub refused its history, but the conversation stayed on their
// screen. A withdrawal reaches the open page at once and closes what it may no longer see.
//
// Its people are the stack's second household's (PersonElsewhereAsync): a grant has every open page of
// the household renew its connection, which in the home caught other collections mid-way. That
// household runs the home's agents on a key of its own; its owner goes to the members page directly.
[Collection(WebChatE2ECollections.Sharing)]
[Trait("Category", "E2E")]
public partial class SeesAllWithdrawnE2ETests(WebChatE2EFixture fixture)
{
    // Someone who sees all reads their own list until they ask for another person's. A conversation started
    // while the list shows another person's is the starter's own: the list moves to theirs and holds its row,
    // rather than leave it in the other person's list. And a withdrawn grant closes the other person's topic
    // they had open. On the way, the writer's half-typed draft outlives the grant being given.
    [SkippableFact]
    public async Task ADraftSurvivesAnAccessChange_ANewConversationStartedWhileListingAnotherPersons_MovesTheListToMine_AndAWithdrawnGrantClosesTheirTopicTheMemberHadOpen()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var reader = $"Reader {tag}";
        var owner = await fixture.CreatePageSignedInAsync((await PersonAsync($"Owner {tag}", "owner")).Session);
        await using var writerContext = await ContextOfAsync(owner, (await PersonAsync($"Writer {tag}", "member")).Session);
        await using var readerContext = await ContextOfAsync(owner, (await PersonAsync(reader, "member")).Session);

        var writer = await writerContext.NewPageAsync();
        var writerHeard = await HeardOnAsync(writer);
        await WebChatE2ETests.GotoWebChatAsync(writer, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(writer);
        var words = $"Private {tag}: answer in one short sentence.";
        await ExpectOrDescribeAsync(writer, writerHeard, () => SendAsync(writer, words));
        await ExpectOrDescribeAsync(writer, writerHeard, () =>
            writer.Locator(".topic-item", new PageLocatorOptions { HasText = $"Private {tag}" })
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 }));

        // Somebody's grant changing renews every open page of the household. A person typing meanwhile
        // keeps what they typed: the renewal is the page's business, the draft is theirs (once in a loaded
        // run the composer came back from a renewal empty, and the send it was about to make never
        // happened). The writer is the one typing here, as the grant below is given to the reader.
        var input = writer.Locator("textarea.chat-input");
        var draft = $"Half a thought {tag}";
        await TypeIntoAsync(input, draft);
        writerHeard.Mark("typed");
        var renewals = Renewals(writerHeard);

        await SetSeesAllAsync(owner, reader, true);

        // The renewal heard and over: the composer disabled while it lasted, enabled again after.
        await Eventually.Until(() => Renewals(writerHeard) > renewals, "the writer's page to hear the access change");
        await Assertions.Expect(input).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 30_000 });
        await Eventually.Settle();
        await ExpectOrDescribeAsync(writer, writerHeard, () => Assertions.Expect(input).ToHaveValueAsync(draft));

        var page = await readerContext.NewPageAsync();
        var heard = await HeardOnAsync(page);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);

        var whose = page.GetByLabel("Whose conversations");
        await Assertions.Expect(whose).ToHaveValueAsync("mine", new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 });
        var row = page.Locator(".topic-item", new PageLocatorOptions { HasText = $"Private {tag}" });
        await Assertions.Expect(row).ToHaveCountAsync(0);
        await Assertions.Expect(whose.Locator("option", new LocatorLocatorOptions { HasText = $"Writer {tag}'s" }))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await whose.SelectOptionAsync(new SelectOptionValue { Label = $"Writer {tag}'s" });
        await ExpectOrDescribeAsync(page, heard, () => row.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 }));

        await ExpectOrDescribeAsync(page, heard, () => SendAsync(page, $"Mine {tag}: answer in one short sentence."));
        await ExpectOrDescribeAsync(page, heard,
            () => Assertions.Expect(whose).ToHaveValueAsync("mine", new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 }));
        await page.Locator(".topic-item", new PageLocatorOptions { HasText = $"Mine {tag}" })
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        await Assertions.Expect(row).ToHaveCountAsync(0);

        await whose.SelectOptionAsync(new SelectOptionValue { Label = $"Writer {tag}'s" });
        await ExpectOrDescribeAsync(page, heard, () => row.ClickAsync(new LocatorClickOptions { Timeout = 60_000 }));
        var shown = page.Locator(".chat-message", new PageLocatorOptions { HasText = words });
        // Described from both ends when it does not show: what the reader's page heard and holds, and
        // whether the writer's own page still shows the words it sent.
        await ExpectOrDescribeAsync(page, heard, async () =>
        {
            try
            {
                await Assertions.Expect(shown).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
            }
            catch (PlaywrightException failure)
            {
                throw new PlaywrightException(
                    $"{failure.Message}\n--- the writer's page ---\n{await DescribeAsync(writer, writerHeard)}\n--- the reader's conversation ---\n"
                    + string.Join("\n", await page.Locator(".chat-message, .topic-item.selected, .toast").AllInnerTextsAsync()), failure);
            }
        });

        await SetSeesAllAsync(owner, reader, false);

        await Assertions.Expect(row).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        await Assertions.Expect(shown).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }

    // A draft is in the box before anything is asked of it. A fill checks the composer can take words and then
    // types them, two trips apart, and a sibling's renewal disabling it between them leaves the words nowhere,
    // as a keystroke into a disabled box goes nowhere (once in a loaded run, three renewals in seven seconds).
    private static async Task TypeIntoAsync(ILocator input, string draft)
    {
        foreach (var attempt in Enumerable.Range(1, 3))
        {
            await Assertions.Expect(input).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 30_000 });
            await input.FillAsync(draft);
            if (await input.InputValueAsync() == draft || attempt == 3)
            {
                break;
            }
        }

        await Assertions.Expect(input).ToHaveValueAsync(draft);
    }

    private static int Renewals(PageLog heard) =>
        heard.Lines.Count(line => line.EndsWith("OnAccessChanged", StringComparison.Ordinal));

    // Sent the way a person sends, not pressed blind. Every page of this household renews its connection
    // whenever anybody's role or grant changes in it — siblings in other collections change them at any
    // moment — and the composer is disabled while that lasts: an Enter pressed into it then reaches
    // nothing, and the words simply stay put. Send waits for a control that can take them (through any
    // approval a sibling's reply leaked over the page), and is made again while the words are unsent. It
    // never sends twice: words that left are drawn in the conversation, and words in neither the composer
    // nor the conversation are typed again (once in a loaded run, a page renewed as it first connected
    // came back with the composer empty and no Send to press).
    //
    // Sent is the words drawn, never the composer emptied: a send takes them out of the composer before
    // the hub has them, and one a second renewal cut off again hands them back with a toast (five renewals
    // in eight seconds as the page first connected, and the words sat in the composer for the half minute
    // the list was waited on).
    private static async Task SendAsync(IPage page, string words)
    {
        var input = page.Locator("textarea.chat-input");
        var send = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Send", Exact = true });
        var sent = page.Locator(".chat-message.user", new PageLocatorOptions { HasText = words });
        foreach (var attempt in Enumerable.Range(1, SendAttempts))
        {
            if (await sent.CountAsync() > 0)
            {
                return;
            }

            if (await input.InputValueAsync() != words)
            {
                await input.FillAsync(words);
            }

            try
            {
                await WebChatE2ETests.ClickThroughApprovalsAsync(page, send);
                // Taken first: the click is handled a frame or more later, and the words still in the
                // composer until then would read as handed back, and be sent twice.
                await page.WaitForFunctionAsync(TakenFromTheComposer, words, new PageWaitForFunctionOptions { Timeout = 5_000 });
                await page.WaitForFunctionAsync(DrawnOrHandedBack, words, new PageWaitForFunctionOptions { Timeout = 30_000 });
            }
            catch (Exception ex) when ((ex is PlaywrightException or TimeoutException) && attempt < SendAttempts)
            {
            }
        }

        await Assertions.Expect(sent).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
    }

    private const int SendAttempts = 5;

    private const string TakenFromTheComposer =
        "words => document.querySelector('textarea.chat-input')?.value !== words";

    private const string DrawnOrHandedBack =
        """
        words => [...document.querySelectorAll('.chat-message.user')].some(m => m.textContent.includes(words))
            || document.querySelector('textarea.chat-input')?.value === words
        """;

    // What the page held when the list did not move: whether the words are still in the composer (the
    // send never left) or gone (it left and died), what it was told, and when the household's access
    // changes reached it — each renews the page's connection, and siblings in other collections make
    // them in this household at any moment.
    private static async Task ExpectOrDescribeAsync(IPage page, PageLog heard, Func<Task> expectation)
    {
        try
        {
            await expectation();
        }
        catch (Exception failure) when (failure is PlaywrightException or TimeoutException)
        {
            throw new PlaywrightException($"{failure.Message}\n--- what the page held ---\n{await DescribeAsync(page, heard)}", failure);
        }
    }

    private static async Task<string> DescribeAsync(IPage page, PageLog heard)
    {
        var quick = new LocatorInputValueOptions { Timeout = 2_000 };
        async Task<string> readOrReason(Func<Task<string>> read)
        {
            try
            {
                return await read();
            }
            catch (Exception ex)
            {
                return $"(unread: {ex.GetType().Name})";
            }
        }

        var composer = page.Locator("textarea.chat-input");
        return string.Join("\n",
            $"composer: '{await readOrReason(() => composer.InputValueAsync(quick))}', disabled: {await readOrReason(async () => (await composer.IsDisabledAsync(new LocatorIsDisabledOptions { Timeout = 2_000 })).ToString())}",
            $"filter: {await readOrReason(() => page.GetByLabel("Whose conversations").InputValueAsync(quick))}",
            $"connection: {await readOrReason(async () => (await page.Locator(".connection-status").AllInnerTextsAsync()).FirstOrDefault() ?? "")}",
            $"toasts: [{await readOrReason(async () => string.Join(" | ", await page.Locator(".toast-message").AllInnerTextsAsync()))}]",
            $"rows: [{await readOrReason(async () => string.Join(" | ", await page.Locator(".topic-item").AllInnerTextsAsync()))}]",
            $"timeline:\n  {string.Join("\n  ", heard.Lines)}");
    }

    private static async Task<PageLog> HeardOnAsync(IPage page)
    {
        var log = new PageLog();

        // The composer's connection, as the page drew it: a renewal disables it while it lasts.
        await page.AddInitScriptAsync("""
            (() => {
                let last = '';
                new MutationObserver(() => {
                    const input = document.querySelector('textarea.chat-input');
                    const status = document.querySelector('.connection-status')?.textContent?.trim() ?? '';
                    const now = `composer ${input ? (input.disabled ? 'disabled' : 'enabled') : 'absent'}, ${status}`;
                    if (now !== last) {
                        last = now;
                        console.warn(`[e2e] ${now}`);
                    }
                }).observe(document, { subtree: true, childList: true, attributes: true, characterData: true });

                // And its words: every write to the composer's value, with who wrote it, and every input
                // the page heard (once in a loaded run a draft was gone after a renewal with nothing to say
                // how). A brand-new composer is said too, so a remount shows.
                const said = (v) => JSON.stringify(String(v).slice(0, 24));
                const value = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value');
                Object.defineProperty(HTMLTextAreaElement.prototype, 'value', {
                    configurable: true,
                    get() { return value.get.call(this); },
                    set(v) {
                        if (this.classList?.contains('chat-input')) {
                            const by = (new Error().stack ?? '').split('\n').slice(2, 6).map(l => l.trim()).join(' < ');
                            console.warn(`[e2e] composer value set ${said(v)} over ${said(value.get.call(this))} by ${by}`);
                        }
                        value.set.call(this, v);
                    }
                });
                document.addEventListener('input', e => {
                    if (e.target.classList?.contains('chat-input')) {
                        console.warn(`[e2e] composer input ${said(e.target.value)}`);
                    }
                }, true);
                let composer = null;
                new MutationObserver(() => {
                    const input = document.querySelector('textarea.chat-input');
                    if (input && input !== composer) {
                        console.warn(`[e2e] composer ${composer ? 'replaced' : 'first drawn'} (${input.getAttribute('_bl_') ?? [...input.attributes].map(a => a.name).filter(n => n.startsWith('_bl_')).join()})`);
                        composer = input;
                    }
                }).observe(document, { subtree: true, childList: true });
            })();
            """);
        page.WebSocket += (_, socket) => socket.FrameReceived += (_, frame) =>
        {
            if (frame.Text?.Contains("OnAccessChanged", StringComparison.Ordinal) == true)
            {
                log.Mark("OnAccessChanged");
            }
        };
        page.Console += (_, message) =>
        {
            if (message.Type is "error" or "warning")
            {
                log.Mark($"console {message.Type}: {message.Text}");
            }
        };
        return log;
    }

    private sealed class PageLog
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];

        public void Mark(string what)
        {
            lock (_gate)
            {
                _lines.Add($"{DateTime.UtcNow:HH:mm:ss.fff} {what}");
            }
        }

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate)
                {
                    return [.. _lines];
                }
            }
        }
    }

    private async Task SetSeesAllAsync(IPage owner, string name, bool seesAll)
    {
        if (!owner.Url.EndsWith("/admin/members", StringComparison.Ordinal))
        {
            await owner.GotoAsync(fixture.DefaultSpaceUrl + "admin/members");
            await Assertions.Expect(owner).ToHaveURLAsync(new Regex("/admin/members$"), new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        }

        var row = owner.GetByRole(AriaRole.Article, new PageGetByRoleOptions { Name = name });
        await row.GetByLabel("Sees all conversations").SetCheckedAsync(seesAll, new LocatorSetCheckedOptions { Timeout = 60_000 });
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save" }).ClickAsync();
        await Assertions.Expect(owner.GetByRole(AriaRole.Status)).ToHaveTextAsync("Saved.");
    }

    // The fixture keeps one page of its own at a time, and this test needs three people at once.
    private async Task<IBrowserContext> ContextOfAsync(IPage beside, string session)
    {
        var context = await beside.Context.Browser!.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true });
        await context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = WebChatE2EFixture.SessionCookieName, Value = session, Url = fixture.WebChatUrl,
                HttpOnly = true, SameSite = SameSiteAttribute.Lax
            }
        ]);
        return context;
    }

    private async Task<(string User, string Session)> PersonAsync(string name, string role)
    {
        return await fixture.PersonElsewhereAsync(name, role);
    }

}