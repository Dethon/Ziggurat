using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The microphone's longer runs — the cap, the screen held awake, the path a dictation opens on —
// in a collection of their own: as one chain with the holds and the tap they were the run's tail.
[Collection(WebChatE2ECollections.DictationLong)]
[Trait("Category", "E2E")]
public sealed class WebChatDictationLongE2ETests(WebChatE2EFixture fixture)
    : DictationE2EBase(fixture)
{
    // Short enough that the cap case need not wait out the stack's two minutes, and long enough
    // that opening the microphone and the press that precedes it both fit inside it comfortably.
    private const int CapMs = 4_000;

    // A pocketed phone must not record indefinitely. The cap is the server's number, learned
    // through the same limits call the attachment rules arrive on — the client carries none.
    [SkippableFact]
    public async Task ADictationThatRunsPastTheCap_StopsItselfAndTranscribesWhatItHas()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        Fixture.TranscriptionStatus = 200;
        Fixture.Transcript = "se paró solo";

        await OnATouchScreenAsync(async page =>
        {
            // The stack's cap is two minutes, which is the number every other case here needs to be
            // out of its way. The limits response lands whenever the connection produces it, so the
            // configuration is pinned first: nothing may put the stack's number back over this case's.
            await page.EvaluateAsync(
                """
                () => {
                    const { configure, _limits } = window.dictation;
                    window.dictation.configure = () => {};
                    window.__unpatch = () => Object.assign(window.dictation, { configure, _limits });
                }
                """);

            var cdp = await page.Context.NewCDPSessionAsync(page);
            var mic = await PressableMicAsync(page);

            await TouchAsync(cdp, "touchStart", Point(mic.X, mic.Y));
            await Assertions.Expect(page.Locator("[data-testid=dictation-strip]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

            // The cap counts from the press, and the microphone takes as long as the machine takes to
            // open — five seconds under Chromium's fake device here. A cap shortened before the press
            // went off before there was anything to record, and the case reported "the microphone had
            // not finished opening" on every run. So it is shortened only now, to this many seconds
            // past wherever the clock has got to, and re-armed as the ticket would re-arm it.
            await page.EvaluateAsync(
                "() => { const d = window.dictation; const run = d._run;"
                + " d._limits = { maxMs: performance.now() - run.startedAt + " + CapMs + ", minMs: d._limits.minMs };"
                + " d._armCap(run); }");

            // Never released: the words arrive because the recording ended itself.
            await Assertions.Expect(page.Locator("textarea.chat-input"))
                .ToHaveValueAsync(
                    "se paró solo",
                    new LocatorAssertionsToHaveValueOptions { Timeout = CapMs + 30_000 });

            await TouchAsync(cdp, "touchEnd");
            await page.EvaluateAsync("() => window.__unpatch()");
        });
    }

    // A phone dims and locks a screen nothing has touched for a while, and someone holding the
    // microphone and talking into it is touching nothing: the longer the dictation, the likelier it
    // is cut off by the screen going out. On this app that is not merely dark — the lock hides the
    // page, and a hidden page throws the recording away — so a sentence spoken into a phone left to
    // itself ends as nothing at all. The screen is asked to stay awake for exactly as long as the
    // microphone is open, and the lock is let go at both ends a recording has: the release that
    // transcribes it, and the slide that throws it away. A lock still held after that is a phone
    // that never sleeps again.
    [SkippableFact]
    public async Task ADictationInFlight_HoldsTheScreenAwakeAndLetsGoWhenItEnds()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        Fixture.TranscriptionStatus = 200;
        Fixture.Transcript = "la pantalla sigue encendida";

        await OnATouchScreenAsync(async page =>
        {
            // Every lock the page asks for, kept where the test can ask about it afterwards. Stubbed
            // rather than taken for real because a headless browser on a machine with no screen is not
            // where the platform's own answer means anything; what is being pinned is that this app asks
            // and lets go, at the right two moments.
            await page.EvaluateAsync(
                """
                () => {
                    window.__locks = [];
                    Object.defineProperty(navigator, 'wakeLock', {
                        configurable: true,
                        value: {
                            request: async type => {
                                const lock = {
                                    type: type,
                                    released: false,
                                    release: async () => { lock.released = true; }
                                };
                                window.__locks.push(lock);
                                return lock;
                            }
                        }
                    });
                }
                """);

            var cdp = await page.Context.NewCDPSessionAsync(page);
            var mic = await PressableMicAsync(page);

            // A recording that ends as words.
            await TouchAsync(cdp, "touchStart", Point(mic.X, mic.Y));
            await Assertions.Expect(page.Locator("[data-testid=dictation-strip]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

            // The lock is asked for at the press and granted a turn later, so it is waited for as the
            // state it is rather than assumed to be there by the time the strip is.
            await page.WaitForFunctionAsync(
                "() => window.__locks.length > 0",
                null,
                new PageWaitForFunctionOptions { Timeout = 15_000 });
            var held = await page.EvaluateAsync<string[]>(
                "() => window.__locks.filter(l => !l.released).map(l => l.type)");
            held.ShouldBe(["screen"]);

            // Held until the recorder holds the audio, not for a span from the strip: in a loaded run a hold
            // timed so let go before the sound arrived and the composer stayed empty.
            await HoldUntilRecordedAsync(page, HoldMs * FakeMicrophoneAudio.TranscriptionRate / 1_000, HoldMs);
            await TouchAsync(cdp, "touchEnd");

            await ExpectDictatedAsync(page, "la pantalla sigue encendida");
            (await page.EvaluateAsync<bool>("() => window.__locks.every(l => l.released)"))
                .ShouldBeTrue("the screen was still being held awake after the dictation ended");

            // And a recording thrown away, which ends down a different path entirely.
            await page.Locator("textarea.chat-input").FillAsync("");
            var again = await PressableMicAsync(page);
            await TouchAsync(cdp, "touchStart", Point(again.X, again.Y));
            await page.WaitForFunctionAsync(
                "() => window.__locks.length > 1",
                null,
                new PageWaitForFunctionOptions { Timeout = 15_000 });
            await TouchAsync(cdp, "touchMove", Point(again.X - 120, again.Y));
            await TouchAsync(cdp, "touchEnd");

            await Assertions.Expect(page.Locator("[data-testid=dictation-strip]")).ToBeHiddenAsync();
            await page.WaitForFunctionAsync(
                "() => window.__locks.every(l => l.released)",
                null,
                new PageWaitForFunctionOptions { Timeout = 15_000 });
        });
    }
}