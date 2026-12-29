using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;

namespace Tests.E2E.WebChat;

// The microphone itself: holding it, tapping it, and what a held dictation traces. The cap, the
// screen held awake and the path it opens on are WebChatDictationLongE2ETests'.
[Collection(WebChatE2ECollections.Dictation)]
[Trait("Category", "E2E")]
public sealed class WebChatDictationE2ETests(WebChatE2EFixture fixture)
    : DictationE2EBase(fixture)
{
    // The whole of a good dictation: a held microphone, a finger that drifts a little while it is
    // held, words in the composer, and a recording whose bytes are what whisper can actually read.
    //
    // Opened once and on the processed path, the verdict of the route experiment made permanent. The
    // wedge that kept coming back was per-path: the raw capture path came up born-dead until a reboot
    // while the processed path recorded fine through the same wedge, confirmed live on the phone that
    // suffers it. So every open asks for echo cancellation, with no probe, no mid-run swap and no
    // remembered route: one grant per dictation, wedge-immune by default.
    // Two composers are on the page and one microphone: what is said into a side chat's is its own, and the main chat's
    // is no longer than it was.
    [SkippableFact]
    public async Task SpokenIntoASideChat_TheWordsLandInItsOwnComposer()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        Fixture.TranscriptionStatus = 200;
        Fixture.Transcript = "dicho al margen";
        var tag = Guid.NewGuid().ToString("N")[..4];

        await OnATouchScreenAsync(async page =>
        {
            var side = page.Locator("[data-testid=side-chat]");
            var answered = new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 };
            await QueueE2E.SendAsync(page, $"Reply with only the word SPOKEN{tag}. Do not call any tools.");
            await Assertions.Expect(page.Locator(".chat-message.assistant")).ToHaveTextAsync(new Regex($"SPOKEN{tag}"), answered);
            await QueueE2E.IdleAsync(page);
            await QueueE2E.SendAsync(page, "/btw");

            var mic = side.Locator("[data-testid=dictation-mic]");
            await Assertions.Expect(mic).ToBeEnabledAsync();
            await page.WaitForFunctionAsync("() => window.dictation._mics.size === 2");
            await mic.PressAsync("Enter");
            await WithTraceAsync(page, () => Assertions.Expect(side.Locator("[data-testid=dictation-stop]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 }));
            await Assertions.Expect(page.Locator(".chat-container [data-testid=dictation-strip]")).ToHaveCountAsync(0);
            await HoldUntilRecordedAsync(page, FakeMicrophoneAudio.TranscriptionRate, 1_000);
            await WebChatE2ETests.ClickThroughApprovalsAsync(page, side.Locator("[data-testid=dictation-stop]"));

            await WithTraceAsync(page, () => Assertions.Expect(side.Locator("textarea.chat-input"))
                .ToHaveValueAsync("dicho al margen", new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 }));
            await Assertions.Expect(page.Locator(".chat-container textarea.chat-input")).ToHaveValueAsync("");
        }, size: (1440, 900));
    }

    [SkippableFact]
    public async Task HoldingTheMicrophoneAndLettingGo_PutsTheWordsInTheComposerToSend_AndASecondTracesWhatItHeard()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        Fixture.TranscriptionStatus = 200;
        Fixture.Transcript = "hola desde el micrófono";

        await OnATouchScreenAsync(async page =>
        {
            await page.EvaluateAsync(
                """
                () => {
                    window.__opens = [];
                    const open = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
                    navigator.mediaDevices.getUserMedia = constraints => {
                        window.__opens.push(constraints);
                        return open(constraints);
                    };
                }
                """);
            var cdp = await page.Context.NewCDPSessionAsync(page);
            var mic = await PressableMicAsync(page);

            await TouchAsync(cdp, "touchStart", Point(mic.X, mic.Y));
            await Assertions.Expect(page.Locator("[data-testid=dictation-strip]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

            // A finger that drifts a little is still a finger holding the button down: only distance
            // past a threshold means anything, and this is well inside every one of them.
            foreach (var step in Enumerable.Range(1, 4))
            {
                await TouchAsync(cdp, "touchMove", Point(mic.X - step * 5, mic.Y - step * 3));
                await Task.Delay(60);
            }
            // Past the opening transient, the measured window, and the closing one.
            await HoldUntilRecordedAsync(page,
                FakeMicrophoneAudio.TranscriptionRate / 5 + 8192 + FakeMicrophoneAudio.TranscriptionRate / 5, SpectrumHoldMs);
            await TouchAsync(cdp, "touchEnd");

            // The words land in the composer, not in a message: the person is always the one who
            // presses send.
            var composer = page.Locator("textarea.chat-input");
            await ExpectDictatedAsync(page, "hola desde el micrófono");
            (await page.EvaluateAsync<int>("() => window.__opens.length")).ShouldBe(1);
            (await page.EvaluateAsync<bool>("() => window.__opens[0].audio.echoCancellation === true")).ShouldBeTrue();
            await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(0);

            // One control in that spot, always the one the person is about to use: with something to
            // send, the microphone is off screen rather than standing beside Send.
            await Assertions.Expect(page.Locator("[data-testid=composer-send]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
            await Assertions.Expect(page.Locator("[data-testid=dictation-mic]")).ToBeHiddenAsync();

            // A finger's keyboard has no Shift to hold: there Enter is the new line, and Send is the
            // button.
            await composer.PressAsync("Enter");
            await Assertions.Expect(composer).ToHaveValueAsync("hola desde el micrófono\n");
            await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(0);
            await composer.PressAsync("Backspace");
            await WebChatE2ETests.SendAsync(composer);
            await Assertions.Expect(page.Locator(".chat-message.user").First)
                .ToContainTextAsync("hola desde el micrófono", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });

            // What whisper is actually fed. MediaRecorder's Opus is what a browser reaches for by
            // default and what lemonade answers 400 to, so the format is the feature, not a detail.
            var wav = Fixture.LastAudio.ShouldNotBeNull();
            System.Text.Encoding.ASCII.GetString(wav[..4]).ShouldBe("RIFF");
            System.Text.Encoding.ASCII.GetString(wav[8..12]).ShouldBe("WAVE");
            BitConverter.ToInt16(wav, 22).ShouldBe((short)1);      // mono
            BitConverter.ToInt32(wav, 24).ShouldBe(16_000);
            BitConverter.ToInt16(wav, 34).ShouldBe((short)16);     // s16le
            // A recording of nothing has a header and no samples, which is what a graph that never
            // pulled the worklet produces.
            BitConverter.ToInt32(wav, 40).ShouldBeGreaterThan(0);

            // Dropping to 16 kHz is the step that can quietly ruin a recording: everything above 8 kHz
            // in the captured signal folds back down on top of the speech unless it is filtered away
            // first. The fake microphone plays a 1 kHz tone that must survive and a 12 kHz tone that
            // must not reappear at 4 kHz.
            var samples = FakeMicrophoneAudio.Samples(wav);
            // Past the microphone opening and short of it closing, so neither end's transient is
            // measured as content.
            var window = samples.Skip(FakeMicrophoneAudio.TranscriptionRate / 5).Take(8192).ToArray();
            window.Length.ShouldBe(8192, "the recording is too short to measure");

            var speech = FakeMicrophoneAudio.MagnitudeAt(
                window, FakeMicrophoneAudio.SpeechToneHz, FakeMicrophoneAudio.TranscriptionRate);
            var alias = FakeMicrophoneAudio.MagnitudeAt(
                window, FakeMicrophoneAudio.AliasHz, FakeMicrophoneAudio.TranscriptionRate);

            // Neither silence nor a wall of clipping: a recording that is either is one no transcriber
            // can do anything with, however clean its spectrum.
            var rms = Math.Sqrt(window.Sum(s => s * s) / window.Length);
            rms.ShouldBeGreaterThan(0.02);
            rms.ShouldBeLessThan(0.71);

            speech.ShouldBeGreaterThan(0.01, "the 1 kHz tone did not survive the recording");
            var decibels = 20 * Math.Log10(alias / speech);
            decibels.ShouldBeLessThan(-20, $"12 kHz folded back to 4 kHz at {decibels:F1} dB");

            // The trace is the only witness on a phone, and this is what it must be able to say for the
            // failure that is actually reported from there: a capture that starts, goes quiet mid-run, and
            // leaves nothing. Three lines carry that diagnosis. The script line says which build spoke, so
            // "still broken" after a deploy is distinguishable from "the fix never arrived". The track lines
            // timestamp the platform taking the microphone away mid-run, which is the one event a phone
            // fires and a desktop never does. And the recorded line carries the peak and when sound was
            // last heard, because a count of samples cannot tell zeros from speech: a silent capture and a
            // working one both fill batches at the same rate. Asked of a second dictation on the same page.
            Fixture.Transcript = "quedó registrado";
            (await page.EvaluateAsync<string>("() => window.dictation.diagnostics()")).ShouldContain("script:");
            mic = await PressableMicAsync(page);
            await TouchAsync(cdp, "touchStart", Point(mic.X, mic.Y));
            await Assertions.Expect(page.Locator("[data-testid=dictation-strip]"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

            // What Android does mid-run when the platform takes the capture away, played onto the live
            // track. A dispatched event does not flip track.muted, but the listener it reaches is the
            // one the real event reaches, and the listener is what is under test.
            await page.EvaluateAsync(
                """
                () => {
                    const track = window.dictation._run.stream.getAudioTracks()[0];
                    track.dispatchEvent(new Event('mute'));
                    track.dispatchEvent(new Event('unmute'));
                }
                """);

            await HoldUntilRecordedAsync(page, HoldMs * FakeMicrophoneAudio.TranscriptionRate / 1_000, HoldMs);
            await TouchAsync(cdp, "touchEnd");

            await ExpectDictatedAsync(page, "quedó registrado");

            // The context closes after the upload, and its own statechange handler is what writes the
            // line, the same handler that names a phone suspending the graph mid-run: this dictation's is
            // the second.
            await page.WaitForFunctionAsync(
                "() => window.dictation.diagnostics().split('context: closed').length > 2",
                null,
                new PageWaitForFunctionOptions { Timeout = 15_000 });

            var trace = await page.EvaluateAsync<string>("() => window.dictation.diagnostics()");
            trace.ShouldContain("track: mute");
            trace.ShouldContain("track: unmute");
            trace.ShouldMatch(@"peak -?\d+ dB");
            trace.ShouldMatch(@"last sound at \d+ms");
        });
    }

    // A mis-tap must cost nothing: no recording, no request, and a short hint saying what to do
    // instead — not a refusal, because nothing went wrong.
    [SkippableFact]
    public async Task TappingTheMicrophone_RecordsNothingAndSaysToHoldIt()
    {
        Skip.If(string.IsNullOrEmpty(Fixture.WebChatUrl), "WebChat stack not available");
        Fixture.TranscriptionStatus = 200;
        Fixture.Transcript = "no debería existir";

        // The press is as long as its own events say, stamped here a tenth of a second apart, and the release
        // is sent well after the 400 ms floor has gone by in real time: a page that timed the gesture by when
        // its handlers ran read every tap on a machine running a second suite as the hold it had become. A tap
        // the wall clock stepped under is no tap (GestureClock), so it is made again on another page.
        for (var (attempt, tapped) = (1, false); !tapped; attempt++)
        {
            await OnATouchScreenAsync(async page =>
            {
                var cdp = await page.Context.NewCDPSessionAsync(page);
                var mic = await PressableMicAsync(page);
                var gesture = new GestureClock();

                await HearthFlickE2ETests.TouchAsync(cdp, "touchStart", gesture.At(0), Point(mic.X, mic.Y));
                await page.WaitForFunctionAsync(
                    "() => window.dictation && window.dictation._run",
                    null,
                    new PageWaitForFunctionOptions { Timeout = 15_000 });
                await Task.Delay(600);
                await HearthFlickE2ETests.TouchAsync(cdp, "touchEnd", gesture.At(0.1));
                if (gesture.Stepped && attempt < 3)
                {
                    await page.CloseAsync();
                    return;
                }

                tapped = true;
                await WithTraceAsync(page, () => Assertions.Expect(page.Locator(".composer-hint"))
                    .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 }));
                await Task.Delay(1_500);
                await Assertions.Expect(page.Locator("textarea.chat-input")).ToHaveValueAsync("");
                await Assertions.Expect(page.Locator(".composer-refusal")).ToBeHiddenAsync();
            });
        }
    }

}