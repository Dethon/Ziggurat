using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// What a chat page heard and held, for a test whose failure is otherwise a locator that never matched: every
// page of a household renews its connection whenever anybody's access changes in it, and siblings in other
// collections change it at any moment.
internal static class PageWatch
{
    // What the page held when the list did not move: whether the words are still in the composer (the
    // send never left) or gone (it left and died), what it was told, and when the household's access
    // changes reached it — each renews the page's connection, and siblings in other collections make
    // them in this household at any moment.
    internal static async Task ExpectOrDescribeAsync(IPage page, PageLog heard, Func<Task> expectation)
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

    internal static async Task<string> DescribeAsync(IPage page, PageLog heard)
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

    internal static async Task<PageLog> HeardOnAsync(IPage page)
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

    internal sealed class PageLog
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
}