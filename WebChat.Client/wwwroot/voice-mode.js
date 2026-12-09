// The browser half of voice mode: the microphone, the listen socket, the cues and the speaker.
// Blazor decides (VoiceModeEffect); nothing here does. No audio crosses into the WASM heap in
// either direction — frames go from the encoder worklet straight onto the socket, and speech comes
// off the hub's response straight into the audio graph.
//
// There is no voice detection here on purpose. The hub ends an utterance with the same gate the
// satellites use, and a second opinion in the page would be a second mechanism to tune.
window.voiceMode = {
    _run: null,

    // Inside the gesture that turned voice mode on: an audio context made anywhere else starts
    // suspended. Answers null once the microphone and the output are open, or why they are not.
    open: async function (callbacks, speechRate) {
        this.close(false);
        if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia
            || !window.AudioWorkletNode || !window.WebSocket) {
            return 'This browser cannot do voice mode.';
        }

        const run = {
            callbacks: callbacks,
            speechRate: speechRate,
            socket: null,
            listening: false,
            // Runs of a reply play one after another in the order they were asked for, each fetched
            // the moment it is asked for so the next is ready when the one before it ends.
            queue: Promise.resolve(),
            pending: 0,
            played: 0,
            asked: 0,
            finishing: false,
            playhead: 0,
            playing: new Set(),
            abort: new AbortController(),
            cues: {}
        };
        this._run = run;

        // Before the permission prompt, which can outlast the press: a context made or resumed
        // after the gesture has lapsed stays suspended, and nothing would ever be heard or said.
        try {
            run.ctx = new AudioContext();
            run.ctx.resume().catch(() => { });
        } catch (error) {
            this._teardown(run);
            return 'Voice mode could not start its audio.';
        }

        try {
            // The capture path dictation settled on, for the reasons written there: echo
            // cancellation selects the path that works on Android and keeps the cues and the
            // reply's tail out of the microphone, noise suppression gates speech mid-sentence, and
            // without automatic gain a phone hears a normal voice some 20 dB down.
            run.stream = await navigator.mediaDevices.getUserMedia({
                audio: { channelCount: 1, echoCancellation: true, noiseSuppression: false, autoGainControl: true }
            });
        } catch (error) {
            this._teardown(run);
            return error && (error.name === 'NotAllowedError' || error.name === 'SecurityError')
                ? 'The microphone is blocked for this site.'
                : 'The microphone could not be opened.';
        }

        try {
            const ctx = run.ctx;
            // Bounded: a context the browser will not start never answers its resume.
            if (ctx.state === 'suspended') {
                await Promise.race([ctx.resume(), new Promise(resolve => setTimeout(resolve, 3000))]);
            }
            if (ctx.state !== 'running') {
                throw new Error('audio context is ' + ctx.state);
            }
            // Dictation's encoder: 16 kHz mono s16le, 128 ms a message, the same on every device.
            await ctx.audioWorklet.addModule('dictation-encoder.js');
            const source = ctx.createMediaStreamSource(run.stream);
            const encoder = new AudioWorkletNode(ctx, 'dictation-encoder');
            encoder.port.onmessage = event => {
                // Frames outside a listen are dropped here: nothing is streamed while a turn is
                // thought about or said, so there is no talking over a reply.
                if (typeof event.data !== 'string' && run.listening
                    && run.socket && run.socket.readyState === WebSocket.OPEN) {
                    run.socket.send(event.data.buffer);
                }
            };
            // A graph that reaches no output is never pulled on Android (dictation.js), so the
            // chain ends at the destination through a gain of zero.
            const silence = ctx.createGain();
            silence.gain.value = 0;
            source.connect(encoder);
            encoder.connect(silence);
            silence.connect(ctx.destination);

            await Promise.all(['awake', 'done'].map(async name => {
                const wav = await (await fetch('sounds/' + name + '.wav')).arrayBuffer();
                run.cues[name] = await ctx.decodeAudioData(wav);
            }));
        } catch (error) {
            console.warn('voice mode could not start', error);
            this._teardown(run);
            return 'Voice mode could not start its audio.';
        }

        if (this._run !== run) {
            this._teardown(run);
            return null;
        }

        await this._useLoudspeaker(run);

        // A hands-free conversation touches nothing, and a phone locks a screen nothing touches.
        if (navigator.wakeLock && navigator.wakeLock.request) {
            run.wake = navigator.wakeLock.request('screen').catch(() => null);
        }
        return null;
    },

    // The cue first, so the person hears the microphone open, then frames until the hub closes.
    listen: function (url, cue) {
        const run = this._run;
        if (!run) return;

        // Dialled while the cue plays, so the microphone is heard from the moment the cue ends and
        // not a connection's time later: people start talking on the cue.
        const socket = new WebSocket(url);
        socket.binaryType = 'arraybuffer';
        run.socket = socket;
        let settled = false;
        let cued = false;
        const hear = () => {
            run.listening = cued && run.socket === socket && socket.readyState === WebSocket.OPEN;
        };
        socket.onopen = hear;
        this._cue(run, cue).then(() => {
            cued = true;
            hear();
        });
        socket.onmessage = event => {
            const heard = JSON.parse(event.data);
            run.listening = false;
            if (heard.type === 'speech-ended') {
                this._invoke(run, 'SpeechEnded');
                return;
            }
            settled = true;
            if (heard.type === 'transcript') {
                this._invoke(run, 'Heard', heard.text);
            } else if (heard.type === 'no-speech') {
                this._invoke(run, 'HeardNothing');
            } else {
                this._invoke(run, 'Failed', heard.text || 'Voice mode could not hear that.');
            }
        };
        socket.onclose = () => {
            run.listening = false;
            if (run.socket === socket) {
                run.socket = null;
            }
            // Closed with no verdict and not by this page: the connection went, mid-listen.
            if (!settled && this._run === run) {
                this._invoke(run, 'Failed', 'Voice mode lost its connection.');
            }
        };
    },

    say: function (url, ticketHeader, ticket, text) {
        const run = this._run;
        if (!run) return;
        run.pending++;
        run.asked++;
        const response = fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', [ticketHeader]: ticket },
            body: JSON.stringify({ text: text }),
            signal: run.abort.signal
        });
        // A run that cannot be fetched is skipped, not fatal: the words are on screen either way.
        response.catch(() => { });
        run.queue = run.queue
            .then(() => this._play(run, response))
            .then(() => { run.played++; })
            .catch(error => { if (this._run === run) console.warn('voice mode could not say a run', error); })
            .then(() => {
                run.pending--;
                this._drained(run);
            });
    },

    // The reply is whole: tell Blazor once the last run has left the speaker.
    finishSaying: function () {
        const run = this._run;
        if (!run) return;
        run.finishing = true;
        this._drained(run);
    },

    // The answer being listened for is no longer wanted: hung up without a word to Blazor.
    stopListening: function () {
        const run = this._run;
        if (!run || !run.socket) return;
        const socket = run.socket;
        run.socket = null;
        run.listening = false;
        socket.onmessage = null;
        socket.onclose = null;
        socket.close();
    },

    close: function (done) {
        const run = this._run;
        if (!run) return;
        this._run = null;
        run.abort.abort();
        run.playing.forEach(source => { try { source.stop(); } catch (_) { } });
        if (run.socket) {
            run.socket.close();
        }
        if (done && run.ctx && run.cues.done) {
            // The cue outlives the conversation by its own length; the graph goes when it has.
            this._cue(run, 'done').then(() => this._teardown(run));
        } else {
            this._teardown(run);
        }
    },

    // A phone with its microphone open is in a call as far as it is concerned, and plays a call
    // where calls are heard: at the ear. This is a call held away from the face, so it is sent to
    // the loudspeaker, as a hands-free call is. Only once the microphone is open: the outputs have
    // no names before that permission.
    _useLoudspeaker: async function (run) {
        try {
            if (!run.ctx.setSinkId || !navigator.mediaDevices.enumerateDevices) {
                this._note('output', 'cannot be chosen here');
                return;
            }
            const outputs = (await navigator.mediaDevices.enumerateDevices())
                .filter(device => device.kind === 'audiooutput');
            const speaker = this._loudspeaker(outputs);
            this._note('outputs', outputs.map(o => o.label || '(unnamed)').join(', ') || 'none listed');
            if (!speaker) return;
            await run.ctx.setSinkId(speaker.deviceId);
            this._note('output', 'sent to ' + speaker.label);
        } catch (error) {
            // Heard at the ear is still heard: the conversation goes on.
            this._note('output', 'left where it was: ' + (error && error.name));
        }
    },

    // The loudspeaker, where there is an earpiece to prefer it to and nothing plugged in or paired
    // that the person chose to listen on instead. A computer has no earpiece, and its default
    // output is already the person's choice.
    _loudspeaker: function (outputs) {
        const named = pattern => outputs.find(output => pattern.test(output.label || ''));
        if (!named(/earpiece/i) || named(/bluetooth|wired|usb/i)) return null;
        return named(/speaker/i) || null;
    },

    // Into dictation's trace (?dictation-trace), the one instrument that reads off a phone.
    _note: function (event, detail) {
        if (window.dictation && window.dictation._note) {
            window.dictation._note('voice ' + event, detail);
        }
    },

    _drained: function (run) {
        if (run.finishing && run.pending === 0 && this._run === run) {
            run.finishing = false;
            // A reply none of which could be said must not be followed by a chime as if it had been.
            const silent = run.asked > 0 && run.played === 0;
            run.asked = 0;
            run.played = 0;
            if (silent) {
                this._invoke(run, 'Failed', 'Voice mode could not say the reply.');
            } else {
                this._invoke(run, 'Said');
            }
        }
    },

    // Raw 16-bit mono at the hub's rate, played as it arrives. Converted to the context's own rate
    // here with one interpolator carried across blocks: handing each block to the browser at the
    // hub's rate has it resample each on its own, and the seams click.
    _play: async function (run, pending) {
        const response = await pending;
        if (!response.ok || !response.body) {
            throw new Error('speech answered ' + response.status);
        }

        const ctx = run.ctx;
        const step = run.speechRate / ctx.sampleRate;
        const reader = response.body.getReader();
        let carried = null;
        let previous = 0;
        let position = 0;
        let last = Promise.resolve();
        while (true) {
            const read = await reader.read();
            if (read.done || this._run !== run) break;
            let bytes = read.value;
            if (carried !== null) {
                const joined = new Uint8Array(bytes.length + 1);
                joined[0] = carried;
                joined.set(bytes, 1);
                bytes = joined;
                carried = null;
            }
            if (bytes.length % 2 === 1) {
                carried = bytes[bytes.length - 1];
                bytes = bytes.subarray(0, bytes.length - 1);
            }
            const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.length);
            const count = bytes.length / 2;
            if (count === 0) continue;

            // position is where the next output sample falls among this block's input samples,
            // with -1 standing for the last sample of the block before.
            const out = [];
            while (position < count - 1 + 1e-9) {
                const whole = Math.floor(position);
                const a = whole < 0 ? previous : view.getInt16(whole * 2, true);
                const b = view.getInt16(Math.min(whole + 1, count - 1) * 2, true);
                out.push((a + (b - a) * (position - whole)) / 32768);
                position += step;
            }
            previous = view.getInt16((count - 1) * 2, true);
            position -= count;
            if (out.length === 0) continue;

            const buffer = ctx.createBuffer(1, out.length, ctx.sampleRate);
            buffer.getChannelData(0).set(out);
            last = this._schedule(run, buffer);
        }
        await last;
    },

    // Back to back on one clock, so blocks that arrive faster than they play queue up without a
    // gap, and one that arrives late starts as soon as it can.
    _schedule: function (run, buffer) {
        const ctx = run.ctx;
        const source = ctx.createBufferSource();
        source.buffer = buffer;
        source.connect(ctx.destination);
        const at = Math.max(run.playhead, ctx.currentTime + 0.03);
        run.playhead = at + buffer.duration;
        run.playing.add(source);
        return new Promise(resolve => {
            source.onended = () => {
                run.playing.delete(source);
                resolve();
            };
            source.start(at);
        });
    },

    _cue: function (run, name) {
        if (!run.ctx || run.ctx.state === 'closed') return Promise.resolve();
        return this._schedule(run, name === 'follow-up' ? this._chime(run.ctx) : run.cues[name]);
    },

    // The satellites' follow-up earcon (ListeningChime): 660 Hz then 990 Hz over 180 ms.
    _chime: function (ctx) {
        const seconds = 0.18;
        const samples = Math.floor(ctx.sampleRate * seconds);
        const fade = ctx.sampleRate * 0.01;
        const buffer = ctx.createBuffer(1, samples, ctx.sampleRate);
        const data = buffer.getChannelData(0);
        for (let i = 0; i < samples; i++) {
            const t = i / ctx.sampleRate;
            const frequency = t < seconds / 2 ? 660 : 990;
            data[i] = Math.sin(2 * Math.PI * frequency * t) * Math.min(1, Math.min(i, samples - i) / fade) * 0.35;
        }
        return buffer;
    },

    _invoke: function (run, method, argument) {
        if (this._run !== run) return;
        const call = argument === undefined
            ? run.callbacks.invokeMethodAsync(method)
            : run.callbacks.invokeMethodAsync(method, argument);
        call.catch(error => console.warn('voice mode callback ' + method + ' failed', error));
    },

    _teardown: function (run) {
        if (this._run === run) {
            this._run = null;
        }
        if (run.stream) {
            run.stream.getTracks().forEach(track => track.stop());
        }
        if (run.wake) {
            run.wake.then(lock => lock && lock.release()).catch(() => { });
        }
        if (run.ctx && run.ctx.state !== 'closed') {
            run.ctx.close().catch(() => { });
        }
    }
};
