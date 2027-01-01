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
            // Open only while somebody is listened to (_openMicrophone).
            stream: null,
            source: null,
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
        //
        // Two of them, because Chrome for Android settles whether an output is a call's or media when
        // it opens it, by whether a microphone is open then, and for five seconds after one is let go
        // hands it to whoever asks for the same buffer. What is said has its own, a tenth of a second,
        // which neither the listening one nor dictation's asks for ('playback' can come out the same as
        // theirs, and so does another sample rate), and nothing sounds on it while the microphone is open.
        try {
            run.ctx = new AudioContext({ latencyHint: 0.1 });
            run.ear = new AudioContext();
            run.ctx.resume().catch(() => { });
            run.ear.resume().catch(() => { });
        } catch (error) {
            this._teardown(run);
            return 'Voice mode could not start its audio.';
        }

        // Asked for here so that a refusal is known before anything is listened for; the first listen
        // has it already open.
        const refusal = await this._openMicrophone(run, () => this._run === run);
        if (refusal) {
            this._teardown(run);
            return refusal;
        }

        try {
            const ear = run.ear;
            await Promise.all([this._started(run.ctx), this._started(ear)]);
            // Dictation's encoder: 16 kHz mono s16le, 128 ms a message, the same on every device.
            await ear.audioWorklet.addModule('dictation-encoder.js');
            const encoder = new AudioWorkletNode(ear, 'dictation-encoder');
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
            const silence = ear.createGain();
            silence.gain.value = 0;
            encoder.connect(silence);
            silence.connect(ear.destination);
            run.encoder = encoder;

            await Promise.all(['awake', 'done'].map(async name => {
                const wav = await (await fetch('sounds/' + name + '.wav')).arrayBuffer();
                run.cues[name] = await run.ctx.decodeAudioData(wav);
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

        // A hands-free conversation touches nothing, and a phone locks a screen nothing touches.
        if (navigator.wakeLock && navigator.wakeLock.request) {
            run.wake = navigator.wakeLock.request('screen').catch(() => null);
        }
        return null;
    },

    // The microphone, then the cue, so the person hears it open, then frames until the hub closes.
    listen: function (url, cue) {
        const run = this._run;
        if (!run) return;

        // Dialled while the microphone opens and the cue plays, so the microphone is heard from the
        // moment the cue ends and not a connection's time later: people start talking on the cue.
        const socket = new WebSocket(url);
        socket.binaryType = 'arraybuffer';
        run.socket = socket;
        let settled = false;
        // The hub has said something of this listen, and the first thing it says is that it is over.
        let over = false;
        let cued = false;
        const hear = () => {
            run.listening = cued && run.socket === socket && socket.readyState === WebSocket.OPEN;
        };
        socket.onopen = hear;
        const wanted = () => this._run === run && run.socket === socket && !over;
        const begin = async () => {
            const refusal = await this._openMicrophone(run, wanted);
            if (!wanted()) return;
            if (refusal) {
                settled = true;
                this._invoke(run, 'Failed', refusal);
                return;
            }
            await this._started(run.ear);
            if (!wanted()) return;
            run.source = run.ear.createMediaStreamSource(run.stream);
            run.source.connect(run.encoder);
            await this._sound(run, run.ear, this._cue(run, cue), run.ear.currentTime + 0.03);
            cued = wanted();
            hear();
        };
        begin().catch(error => {
            console.warn('voice mode could not listen', error);
            if (!wanted()) return;
            settled = true;
            this._invoke(run, 'Failed', 'The microphone could not be opened.');
        });
        socket.onmessage = event => {
            const heard = JSON.parse(event.data);
            over = true;
            if (run.socket === socket) {
                this._closeMicrophone(run);
            }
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
            if (run.socket === socket) {
                run.socket = null;
                this._closeMicrophone(run);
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
        this._closeMicrophone(run);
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
        this._closeMicrophone(run);
        if (done && run.ctx && run.ctx.state !== 'closed' && run.cues.done) {
            // The cue outlives the conversation by its own length; the graph goes when it has.
            this._schedule(run, run.cues.done).then(() => this._teardown(run));
        } else {
            this._teardown(run);
        }
    },

    // Answers why there is no microphone, or null. One that opens after nobody wants it is let go here.
    _openMicrophone: async function (run, wanted) {
        if (run.stream) return null;
        let stream;
        try {
            // The capture path dictation settled on, for the reasons written there: echo
            // cancellation selects the path that works on Android and keeps the cues and the
            // reply's tail out of the microphone, noise suppression gates speech mid-sentence, and
            // without automatic gain a phone hears a normal voice some 20 dB down.
            stream = await navigator.mediaDevices.getUserMedia({
                audio: { channelCount: 1, echoCancellation: true, noiseSuppression: false, autoGainControl: true }
            });
        } catch (error) {
            return error && (error.name === 'NotAllowedError' || error.name === 'SecurityError')
                ? 'The microphone is blocked for this site.'
                : 'The microphone could not be opened.';
        }
        if (wanted() && !run.stream) {
            run.stream = stream;
        } else {
            stream.getTracks().forEach(track => track.stop());
        }
        return null;
    },

    // Closed the moment nobody is listened to, not when the conversation ends. An echo-cancelled
    // microphone puts an Android phone in a call for as long as it is open, and what is played then
    // is a call's: quiet, at the call's own volume or at the ear. Closed, the reply is media, on the
    // loudspeaker. A page cannot choose the output instead: Chrome for Android offers it none.
    //
    // The listening context goes quiet with it: its output may be a call's, and one of those running
    // takes what is said beside it to the ear as well.
    _closeMicrophone: function (run) {
        run.listening = false;
        if (run.source) {
            run.source.disconnect();
            run.source = null;
        }
        if (run.stream) {
            run.stream.getTracks().forEach(track => track.stop());
            run.stream = null;
        }
        if (run.ear && run.ear.state === 'running') {
            run.ear.suspend().catch(() => { });
        }
    },

    // Bounded: a context the browser will not start never answers its resume.
    _started: async function (ctx) {
        if (ctx.state !== 'running') {
            await Promise.race([ctx.resume(), new Promise(resolve => setTimeout(resolve, 3000))]);
        }
        if (ctx.state !== 'running') {
            throw new Error('audio context is ' + ctx.state);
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
        const at = Math.max(run.playhead, run.ctx.currentTime + 0.03);
        run.playhead = at + buffer.duration;
        return this._sound(run, run.ctx, buffer, at);
    },

    _sound: function (run, ctx, buffer, at) {
        const source = ctx.createBufferSource();
        source.buffer = buffer;
        source.connect(ctx.destination);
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
        return name === 'follow-up' ? this._chime(run.ear) : run.cues[name];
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
        this._closeMicrophone(run);
        if (run.wake) {
            run.wake.then(lock => lock && lock.release()).catch(() => { });
        }
        [run.ctx, run.ear].forEach(ctx => {
            if (ctx && ctx.state !== 'closed') {
                ctx.close().catch(() => { });
            }
        });
    }
};
