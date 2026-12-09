using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// One spoken conversation, end to end: the real page script, the real encoder, the listen socket
// and the speech request through Caddy's session check to the hub, the hub's own gate deciding when
// the person stopped, and a whisper and a Kokoro the fixture answers for.
//
// The browser's fake microphone is one endless tone, which no gate can end an utterance on. The
// page is given a microphone it can be told to speak into instead; everything after getUserMedia is
// the app's.
[Collection(WebChatE2ECollections.Dictation)]
[Trait("Category", "E2E")]
public sealed class WebChatVoiceModeE2ETests(WebChatE2EFixture fixture) : DictationE2EBase(fixture)
{
    [SkippableFact]
    public async Task ASpokenTurn_IsSentAnsweredAndSaid_ThenSilenceEndsTheConversation()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        var words = $"voz {Guid.NewGuid():N} dime algo";
        Fixture.TranscriptionStatus = 200;
        Fixture.Transcript = words;

        var page = await OpenAsync();
        var speech = new List<int>();
        page.Response += (_, response) =>
        {
            if (response.Url.Contains("/api/voice-mode/speech", StringComparison.Ordinal))
            {
                lock (speech)
                {
                    speech.Add(response.Status);
                }
            }
        };
        await page.EvaluateAsync(
            """
            () => {
                const ctx = new AudioContext();
                const tone = ctx.createOscillator();
                tone.frequency.value = 600;
                const level = ctx.createGain();
                // Never quite nothing: a room is not digital silence.
                level.gain.value = 0.002;
                const out = ctx.createMediaStreamDestination();
                tone.connect(level);
                level.connect(out);
                tone.start();
                navigator.mediaDevices.getUserMedia = async () => {
                    await ctx.resume();
                    return out.stream;
                };
                window.__voice = {
                    speak: ms => {
                        level.gain.setValueAtTime(0.5, ctx.currentTime);
                        level.gain.setValueAtTime(0.002, ctx.currentTime + ms / 1000);
                    },
                    phases: []
                };
                new MutationObserver(() => {
                    const strip = document.querySelector('[data-testid=voice-strip]');
                    const phase = strip ? strip.dataset.phase : 'off';
                    const seen = window.__voice.phases;
                    if (seen[seen.length - 1] !== phase) seen.push(phase);
                }).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['data-phase'] });
            }
            """);

        await page.Locator("[data-testid=voice-mode]").ClickAsync();
        var strip = page.Locator("[data-testid=voice-strip]");
        await Assertions.Expect(strip).ToHaveAttributeAsync(
            "data-phase", "listening", new LocatorAssertionsToHaveAttributeOptions { Timeout = 30_000 });

        // The gate takes the first audio it hears for the room, so the room is heard first.
        await page.WaitForFunctionAsync(
            "() => window.voiceMode._run && window.voiceMode._run.listening",
            null, new PageWaitForFunctionOptions { Timeout = 30_000 });
        await Task.Delay(500);
        await page.EvaluateAsync("() => window.__voice.speak(900)");

        // Sent as the person's own message, with nobody pressing send.
        await Assertions.Expect(page.Locator(".chat-message.user").Last)
            .ToContainTextAsync(words, new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
        await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });

        // The reply is said, the microphone opens for a follow-up, and nobody speaking into it ends
        // the conversation.
        await SayingWhereItStoppedAsync(page, () =>
            Assertions.Expect(strip).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 }));
        var phases = await page.EvaluateAsync<string[]>("() => window.__voice.phases");
        var seen = string.Join(" ", phases.Where(p => p != "starting"));
        seen.ShouldBe("listening thinking speaking listening off", $"phases: {string.Join(" ", phases)}");
        lock (speech)
        {
            speech.ShouldNotBeEmpty();
            speech.ShouldAllBe(status => status == 200);
        }

        await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(1);
    }

    // Whisper and Kokoro are each household's own voice server's. The stack's second household runs
    // none, so its composer offers neither a microphone nor voice mode: Send holds the spot, as it
    // does for somebody who never dictates.
    [SkippableFact]
    public async Task AHouseholdWithNoVoiceServer_IsOfferedNeitherTheMicrophoneNorVoiceMode()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        var (_, session) = await Fixture.PersonElsewhereAsync($"Quiet {Guid.NewGuid().ToString("N")[..6]}", "owner");
        var page = await Fixture.CreatePageSignedInAsync(session, hasTouch: true);
        await WebChatE2ETests.GotoWebChatAsync(page, Fixture.WebChatUrl);
        await WebChatE2ETests.AppOnScreenAsync(page);

        var waiting = new LocatorAssertionsToBeHiddenOptions { Timeout = 60_000 };
        await Assertions.Expect(page.Locator("[data-testid=dictation-mic]")).ToBeHiddenAsync(waiting);
        await Assertions.Expect(page.Locator("[data-testid=voice-mode]")).ToBeHiddenAsync(waiting);
        await Assertions.Expect(page.Locator("[data-testid=composer-send]")).ToBeVisibleAsync();
    }

    // A conversation that does not end says how far it got: the phases the page showed and what the
    // browser's half was holding.
    private static async Task SayingWhereItStoppedAsync(IPage page, Func<Task> wait)
    {
        try
        {
            await wait();
        }
        catch (PlaywrightException ex)
        {
            var state = await page.EvaluateAsync<string>(
                """
                () => {
                    const run = window.voiceMode._run;
                    return JSON.stringify({
                        phases: window.__voice.phases,
                        run: run && {
                            listening: run.listening, socket: run.socket && run.socket.readyState,
                            pending: run.pending, asked: run.asked, played: run.played,
                            finishing: run.finishing, playing: run.playing.size,
                            playhead: run.playhead, now: run.ctx.currentTime, ctx: run.ctx.state
                        }
                    });
                }
                """);
            throw new PlaywrightException($"{ex.Message}\nVoice mode: {state}", ex);
        }
    }
}