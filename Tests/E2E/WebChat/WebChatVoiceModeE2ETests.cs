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

        await OnATouchScreenAsync(async page =>
        {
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
                    // One of its own for every open, as a browser's is: the page stops what it was given.
                    const opened = [];
                    navigator.mediaDevices.getUserMedia = async () => {
                        await ctx.resume();
                        const stream = out.stream.clone();
                        opened.push(stream);
                        return stream;
                    };
                    const open = () => opened.some(s => s.getTracks().some(t => t.readyState === 'live'));
                    const send = WebSocket.prototype.send;
                    const start = AudioBufferSourceNode.prototype.start;
                    window.__voice = {
                        speak: ms => {
                            level.gain.setValueAtTime(0.5, ctx.currentTime);
                            level.gain.setValueAtTime(0.002, ctx.currentTime + ms / 1000);
                        },
                        phases: [],
                        played: [],
                        framesSent: 0,
                        microphoneOpen: open,
                        close: () => {
                            WebSocket.prototype.send = send;
                            AudioBufferSourceNode.prototype.start = start;
                            return ctx.close();
                        }
                    };
                    AudioBufferSourceNode.prototype.start = function (...args) {
                        const strip = document.querySelector('[data-testid=voice-strip]');
                        window.__voice.played.push(
                            (strip ? strip.dataset.phase : 'off') + ' ' + (open() ? 'open' : 'closed'));
                        return start.apply(this, args);
                    };
                    WebSocket.prototype.send = function (data) {
                        if (window.voiceMode._run && this === window.voiceMode._run.socket) window.__voice.framesSent++;
                        return send.call(this, data);
                    };
                    new MutationObserver(() => {
                        const strip = document.querySelector('[data-testid=voice-strip]');
                        const phase = strip ? strip.dataset.phase : 'off';
                        const seen = window.__voice.phases;
                        // From the strip's first: the page may draw something else before it.
                        if (!strip && seen.length === 0) return;
                        if (seen[seen.length - 1] !== phase) seen.push(phase);
                    }).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['data-phase'] });
                }
                """);

            await page.Locator("[data-testid=voice-mode]").ClickAsync();
            var strip = page.Locator("[data-testid=voice-strip]");
            await Assertions.Expect(strip).ToHaveAttributeAsync(
                "data-phase", "listening", new LocatorAssertionsToHaveAttributeOptions { Timeout = 30_000 });

            // The gate takes the first audio it hears for the room, so the room is heard first: half a second
            // of it sent, and not half a second gone by, in which a busy page may have sent none.
            await page.WaitForFunctionAsync(
                "() => window.__voice.framesSent >= 4",
                null, new PageWaitForFunctionOptions { Timeout = 30_000 });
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

            // A phone whose microphone is open is in a call, and plays at the ear or at a call's volume: the
            // reply is said with it closed. The cues are heard with it open, which is what they say.
            var played = await page.EvaluateAsync<string[]>("() => window.__voice.played");
            played.Distinct().ShouldBe(
                ["listening open", "speaking closed", "off closed"], $"played: {string.Join(", ", played)}");
            (await page.EvaluateAsync<bool>("() => window.__voice.microphoneOpen()")).ShouldBeFalse();

            await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(1);
            await page.EvaluateAsync("() => window.__voice.close()");
        });
    }

    // The microphone is opened again for every listen, so it can be refused or come too late in the middle of a
    // conversation. The page's half alone, with the hub's socket and Blazor stood in for.
    [SkippableFact]
    public async Task AMicrophoneOpenedAgain_IsLetGoWhenNobodyWantsIt_AndItsRefusalIsSaid()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");

        await OnATouchScreenAsync(async page =>
        {
            var seen = await page.EvaluateAsync<string[]>(
                """
                async () => {
                    const Socket = window.WebSocket;
                    const ctx = new AudioContext();
                    const out = ctx.createMediaStreamDestination();
                    const seen = [], opened = [], sockets = [];
                    const live = () => opened.filter(s => s.getTracks().some(t => t.readyState === 'live')).length;
                    const until = async (what, met) => {
                        for (let i = 0; i < 200 && !met(); i++) await new Promise(r => setTimeout(r, 50));
                        if (!met()) throw new Error('never ' + what + ': ' + seen.join(', '));
                    };
                    const give = () => { const s = out.stream.clone(); opened.push(s); return s; };
                    const said = [];
                    const blazor = { invokeMethodAsync: async (method, words) => { said.push([method, words].join(' ').trim()); } };
                    try {
                        window.WebSocket = class {
                            static OPEN = 1;
                            readyState = 1;
                            constructor() { sockets.push(this); setTimeout(() => this.onopen && this.onopen()); }
                            send() { }
                            close() { }
                        };
                        navigator.mediaDevices.getUserMedia = async () => give();
                        seen.push('opens: ' + (await window.voiceMode.open(blazor, 22050) ?? ''));
                        window.voiceMode.listen('', 'awake');
                        await until('listening', () => window.voiceMode._run.listening);
                        seen.push('listening: ' + live());
                        sockets[0].onmessage({ data: '{"type":"speech-ended"}' });
                        seen.push('heard: ' + live());

                        let arrive;
                        navigator.mediaDevices.getUserMedia = () => new Promise(r => { arrive = () => r(give()); });
                        window.voiceMode.listen('', 'follow-up');
                        window.voiceMode.stopListening();
                        arrive();
                        await until('let go', () => opened.length === 2 && live() === 0);
                        seen.push('too late: ' + live());

                        navigator.mediaDevices.getUserMedia = async () => { throw new DOMException('', 'NotReadableError'); };
                        window.voiceMode.listen('', 'follow-up');
                        await until('refused', () => said.some(s => s.startsWith('Failed')));
                        seen.push(...said);
                    } finally {
                        window.voiceMode.close(false);
                        window.WebSocket = Socket;
                        await ctx.close();
                    }
                    return seen;
                }
                """);

            seen.ShouldBe(
            [
                "opens: ", "listening: 1", "heard: 0", "too late: 0",
                "SpeechEnded", "Failed The microphone could not be opened."
            ]);
        });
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