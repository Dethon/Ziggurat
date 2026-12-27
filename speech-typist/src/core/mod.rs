//! The dictation itself: a binding goes down, frames accumulate, segments are cut where the
//! person paused, each becomes a transcript, and each transcript is typed — held, into the
//! window the dictation began in front of; latched, into the window in front when it arrives.
//!
//! Everything outward goes through [`Host`], which is what makes all of this testable in WSL.

use std::collections::VecDeque;
use std::sync::Arc;

use tokio::sync::mpsc;

use crate::config::Config;
use crate::detector::{EnergyDetector, SegmentDetector};
use crate::host::{
    Cue, Host, HostEvent, Injection, KeyCode, TranscribeError, Transcript, TranscriptionRequest,
    TrayState, WindowId,
};
use crate::prompt;
use crate::wav;

#[cfg(test)]
mod tests;

/// One request in flight at a time, strictly in segment order. That is what makes prompt chaining
/// possible and removes any need for a reorder buffer.
struct Attempt {
    request: TranscriptionRequest,
    tries: u8,
}

struct Live {
    key: KeyCode,
    binding: usize,
    /// The mode this dictation began under, so the tray switching mid-dictation cannot change
    /// how a dictation already running ends — or strip the watchdog off a held one.
    latched: bool,
    target: WindowId,
    sample_rate: u32,
    started_ms: u64,
    /// Segments cut but not yet asked of Lemonade.
    waiting: VecDeque<Vec<i16>>,
    inflight: Option<Attempt>,
    /// The key came up (or the watchdog fired): no more audio, but the queue still drains.
    ended: bool,
    /// Held only: the window in front stopped being the target, so nothing more from this
    /// dictation is typed. A latched dictation is never abandoned — its words follow the focus.
    abandoned: bool,
    /// One notification per dictation, not one per segment.
    told: bool,
    /// The previous segment's transcript, for the prompt chain. A segment that produced nothing
    /// leaves it alone rather than clearing it.
    previous: Option<String>,
    /// The window the previous transcript was typed into, so a segment joins with a space only
    /// when the text it would join is actually in front of it.
    typed_in: Option<WindowId>,
    /// Where the audio is cut into segments. Held by the dictation rather than by the core, so a
    /// detector never carries state from one dictation into the next.
    detector: Box<dyn SegmentDetector>,
}

/// What the speech typist starts with: the settings, the file they came from so learn mode can
/// write back to it, and whether that file had to be created.
pub struct Session {
    pub config: Config,
    pub config_path: std::path::PathBuf,
    pub first_run: bool,
}

impl Session {
    /// For tests and for a host that has no file to write back to.
    pub fn transient(config: Config) -> Self {
        Self { config, config_path: std::path::PathBuf::new(), first_run: false }
    }
}

struct Core {
    host: Arc<dyn Host>,
    config: Config,
    config_path: std::path::PathBuf,
    live: Option<Live>,
    /// Survives the dictation it happened in: the error state clears on the next transcript that
    /// arrives, so it never needs a manual reset.
    failing: bool,
    tray: TrayState,
    now_ms: u64,
}

/// What a finished request carries back to the loop.
struct Done(Result<Transcript, TranscribeError>);

/// Injected characters must never act as keys: Enter in a chat box sends a half-finished
/// message, and submitting is the person's own act, not the typist's. Line breaks and tabs
/// become spaces (never doubled), every other control character is dropped, and the
/// surrounding whitespace goes with it. Nothing else is rewritten — whisper already
/// punctuates, and a rewrite layer would fight it.
fn sanitize(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '\r' | '\n' | '\t' => {
                if !out.ends_with(' ') {
                    out.push(' ');
                }
            }
            c if c.is_control() => {}
            c => out.push(c),
        }
    }
    out.trim().to_string()
}

pub async fn run(host: Arc<dyn Host>, mut events: mpsc::Receiver<HostEvent>, session: Session) {
    let mut core = Core {
        host,
        config: session.config,
        config_path: session.config_path,
        live: None,
        failing: false,
        tray: TrayState::Idle,
        now_ms: 0,
    };
    core.announce_bindings();
    if session.first_run {
        core.greet();
    }
    let (done_tx, mut done_rx) = mpsc::channel::<Done>(4);

    loop {
        tokio::select! {
            event = events.recv() => match event {
                None | Some(HostEvent::Quit) => break,
                Some(event) => core.on_event(event, &done_tx),
            },
            Some(done) = done_rx.recv() => core.on_transcribed(done, &done_tx),
        }
    }
    core.abandon_capture();
}

impl Core {
    fn on_event(&mut self, event: HostEvent, done: &mpsc::Sender<Done>) {
        match event {
            HostEvent::BindingDown(key) => self.on_down(key, done),
            HostEvent::BindingUp(key) => self.on_up(key, done),
            HostEvent::Frame(samples) => self.on_frame(samples, done),
            HostEvent::Tick { at_ms } => self.on_tick(at_ms, done),
            HostEvent::DictationModeSet(mode) => self.on_mode(mode),
            HostEvent::BindingLearned { binding, key } => self.on_learned(binding, key),
            HostEvent::Quit => {}
        }
    }

    /// One press to begin and another to end, rather than holding throughout.
    fn latched(&self) -> bool {
        self.config.dictation.mode == crate::config::DictationMode::Latch
    }

    fn announce_bindings(&self) {
        let keys: Vec<KeyCode> = self.config.bindings.iter().map(|b| b.key).collect();
        self.host.set_bindings(&keys);
        self.host.set_dictation_mode(self.config.dictation.mode);
    }

    /// The tray asked for the other mode. A dictation already running keeps the mode it began
    /// under, because `Live` was built with it and switching mid-dictation would leave a person
    /// holding a key that no longer ends anything.
    fn on_mode(&mut self, mode: crate::host::DictationMode) {
        if mode == self.config.dictation.mode {
            return;
        }
        self.config.dictation.mode = mode;
        self.host.set_dictation_mode(mode);
        match crate::config::save_dictation_mode(&self.config_path, mode) {
            Ok(()) => self.host.notify(match mode {
                crate::host::DictationMode::Latch => {
                    "Press to start dictating, and press again to stop."
                }
                crate::host::DictationMode::Hold => "Hold the key while you dictate.",
            }),
            Err(error) => self
                .host
                .notify(&format!("The mode changed, but it could not be saved: {error}")),
        }
    }

    /// F13 is the shipped default because no application uses it, and many keyboards cannot
    /// produce it. Pointing at learn mode on the first run is what stops that from leaving a
    /// person with a binding they cannot press.
    fn greet(&self) {
        let default = self
            .config
            .bindings
            .iter()
            .any(|binding| binding.key == crate::config::DEFAULT_BINDING_KEY);
        if default {
            let how = if self.latched() { "Press F13 to start dictating and again to stop" }
            else { "Hold F13 to dictate" };
            self.host.notify(&format!(
                "{how}. If your keyboard has no F13, use the tray's \"set binding\" menu and \
                 press the key you want instead."
            ));
        }
    }

    fn on_learned(&mut self, binding: usize, key: KeyCode) {
        if self.config.bindings.get(binding).is_none() {
            return;
        }
        // Setting the English key must not silently take the Spanish one's, so a key that is
        // already spoken for is refused rather than moved.
        if let Some(other) = self.config.binding_for(key) {
            if other != binding {
                let language = &self.config.bindings[other].language;
                self.host.notify(&format!("That key is already the {language} binding."));
                return;
            }
        }

        self.config.bindings[binding].key = key;
        self.announce_bindings();
        let language = self.config.bindings[binding].language.clone();
        // Live immediately, whether or not the file could be written: a config that cannot be
        // saved is worth saying so about, and is not a reason to refuse the rebinding.
        match crate::config::save_binding_key(&self.config_path, &self.config.bindings, binding) {
            Ok(()) => self.host.notify(&format!("The {language} binding is that key now.")),
            Err(error) => self.host.notify(&format!(
                "The {language} binding is that key now, but it could not be saved: {error}"
            )),
        }
    }

    fn on_down(&mut self, key: KeyCode, done: &mpsc::Sender<Done>) {
        if let Some(live) = &self.live {
            if live.ended {
                // Its last words are still being written, and the next dictation's would run into
                // them: said aloud, as the person is about to speak to a closed microphone.
                self.cue(Cue::NotTaken);
            } else if live.latched && live.key == key {
                // Latched, the same key pressed again is how the dictation ends. Any other binding
                // is ignored either way: two languages must never interleave into the same window,
                // and the first dictation carries on undisturbed.
                self.stop_listening();
                self.pump(done);
            }
            return;
        }
        let Some(binding) = self.config.binding_for(key) else {
            return;
        };

        let format = match self.host.open_capture() {
            Ok(format) => format,
            Err(error) => {
                self.host.notify(&format!("Could not open the microphone: {error}"));
                self.failing = true;
                self.refresh_tray();
                return;
            }
        };
        // After the device is open, so it means "speak now" rather than "key received".
        self.cue(Cue::Start);

        self.live = Some(Live {
            key,
            binding,
            latched: self.latched(),
            target: self.host.window_in_front(),
            sample_rate: format.sample_rate,
            started_ms: self.now_ms,
            waiting: VecDeque::new(),
            inflight: None,
            ended: false,
            abandoned: false,
            told: false,
            previous: None,
            typed_in: None,
            detector: Box::new(EnergyDetector::new(&self.config.detector, format.sample_rate)),
        });
        self.refresh_tray();
    }

    fn cue(&self, cue: Cue) {
        if self.config.audio.cues.enabled {
            self.host.play_cue(cue);
        }
    }

    fn on_up(&mut self, key: KeyCode, done: &mpsc::Sender<Done>) {
        // Latched, nothing is being held: the key coming up is the person taking their finger off
        // the press that began the dictation, and the next press is what ends it.
        if self.live.as_ref().is_none_or(|live| live.latched || live.key != key) {
            return;
        }
        self.stop_listening();
        self.pump(done);
    }

    fn on_frame(&mut self, samples: Vec<i16>, done: &mpsc::Sender<Done>) {
        let Some(live) = self.live.as_mut() else {
            return;
        };
        if live.ended || live.abandoned {
            return;
        }
        live.waiting.extend(live.detector.push(&samples));
        self.pump(done);
    }

    fn on_tick(&mut self, at_ms: u64, done: &mpsc::Sender<Done>) {
        self.now_ms = at_ms;
        let watchdog_ms = self.config.injection.watchdog_secs * 1_000;
        // Held only. The watchdog recovers a key-up that never arrived — lost to a remote desktop
        // session, fast user switching or a hook that lost its window — which would otherwise
        // hold the microphone for as long as the process lives. Latched, no key-up ends anything,
        // so there is no lost event to recover from and a clock here would only be a cap on how
        // long a person may speak. A latched dictation ends when they press, and not before.
        let expired = self.live.as_ref().is_some_and(|live| {
            !live.latched && !live.ended && at_ms.saturating_sub(live.started_ms) >= watchdog_ms
        });
        if expired {
            self.stop_listening();
            self.pump(done);
        }
    }

    /// The key came up, or the watchdog fired. The audio stops here; the queue still drains.
    fn stop_listening(&mut self) {
        let Some(live) = self.live.as_mut() else {
            return;
        };
        if live.ended {
            return;
        }
        live.ended = true;
        live.waiting.extend(live.detector.flush());
        self.host.close_capture();
    }

    /// Starts the next request if there is one and nothing is in flight, then settles the tray and
    /// clears the dictation once there is nothing left to do.
    fn pump(&mut self, done: &mpsc::Sender<Done>) {
        self.start_next(done);
        let finished = self.live.as_ref().is_some_and(|live| {
            live.ended && live.inflight.is_none() && live.waiting.is_empty()
        });
        if finished {
            self.live = None;
        }
        self.refresh_tray();
    }

    fn start_next(&mut self, done: &mpsc::Sender<Done>) {
        let Some(live) = self.live.as_mut() else {
            return;
        };
        if live.inflight.is_some() || live.abandoned {
            return;
        }
        let Some(segment) = live.waiting.pop_front() else {
            return;
        };
        let binding = &self.config.bindings[live.binding];
        let request = TranscriptionRequest {
            wav: wav::from_pcm(&segment, live.sample_rate),
            language: binding.language.clone(),
            // The chain reads `previous`, which only an accepted transcript writes — so a segment
            // that produced nothing is skipped rather than stalling the ones after it.
            prompt: prompt::compose(
                &binding.vocabulary,
                live.previous.as_deref(),
                self.config.lemonade.max_prompt_chars,
            ),
        };
        live.inflight = Some(Attempt { request: request.clone(), tries: 1 });
        self.send(request, done);
    }

    fn send(&self, request: TranscriptionRequest, done: &mpsc::Sender<Done>) {
        let host = self.host.clone();
        let done = done.clone();
        tokio::spawn(async move {
            let result = host.transcribe(request).await;
            let _ = done.send(Done(result)).await;
        });
    }

    fn on_transcribed(&mut self, Done(result): Done, done: &mpsc::Sender<Done>) {
        let Some(live) = self.live.as_mut() else {
            return;
        };
        let Some(attempt) = live.inflight.take() else {
            return;
        };

        match result {
            Ok(transcript) => {
                self.failing = false;
                self.accept(transcript);
            }
            Err(error) => {
                // Retried exactly once, then dropped: one blip must not cost the whole dictation.
                if attempt.tries < 2 {
                    let request = attempt.request.clone();
                    live.inflight = Some(Attempt { request: request.clone(), tries: attempt.tries + 1 });
                    self.send(request, done);
                    self.refresh_tray();
                    return;
                }
                self.fail(error);
            }
        }
        self.pump(done);
    }

    fn accept(&mut self, transcript: Transcript) {
        let latched = self.live.as_ref().is_some_and(|live| live.latched);
        let text = sanitize(&transcript.text);
        // Dropping a segment is not an error and raises nothing: it is the gate working.
        if text.is_empty() || self.hallucinated(&transcript) {
            return;
        }
        let Some(live) = self.live.as_mut() else {
            return;
        };

        // Held, words in the wrong window are worse than missing words: a changed window means
        // the key was let go and the person moved on, so the target is checked immediately
        // before typing rather than when the segment was cut. Latched there is no key whose
        // release marks the dictation over — moving between windows is part of dictating
        // hands-free, and the words follow the focus.
        let window = self.host.window_in_front();
        if !latched && window != live.target {
            live.abandoned = true;
            live.waiting.clear();
            live.ended = true;
            if !live.told {
                live.told = true;
                self.host.notify("The window changed, so the rest of the dictation was dropped.");
            }
            self.host.close_capture();
            return;
        }

        let joined = if live.typed_in == Some(window) { format!(" {text}") } else { text.clone() };
        // Still held means the binding's key is logically down while these characters are sent.
        // Latched, it never is — asking the host to release a modifier the person is not pressing
        // would leave the keyboard in a state nobody chose.
        let held = (!latched && !live.ended).then_some(live.key);
        let injection = Injection {
            text: &joined,
            held,
            // The configured method, unconditionally: never a decision about which application is
            // in front, because that is a source of surprise and the escape hatch only helps if
            // a person knows when it is in use.
            method: self.config.injection.method,
        };
        if let Err(error) = self.host.inject(injection) {
            self.tell_once(&format!("Could not type the transcript: {error}"));
            self.failing = true;
            return;
        }
        let live = self.live.as_mut().expect("a live dictation cannot end during injection");
        live.typed_in = Some(window);
        live.previous = Some(text);
    }

    /// Whisper hallucinates on quiet audio — a stock "Thank you.", subtitle credits — and without
    /// this the fan, the air conditioning and a mechanical keyboard put words nobody said into a
    /// person's document.
    ///
    /// A signal that is absent or malformed means no signal, and the transcript is typed anyway.
    /// Failing open is the same choice the .NET client makes and for the same reason: a
    /// shortcoming in the response must never silently swallow words that were actually said.
    fn hallucinated(&self, transcript: &Transcript) -> bool {
        let gate = &self.config.gate;
        transcript.no_speech_prob.is_some_and(|p| p > gate.max_no_speech_prob)
            || transcript.avg_logprob.is_some_and(|p| p < gate.min_avg_logprob)
    }

    fn fail(&mut self, error: TranscribeError) {
        self.failing = true;
        self.tell_once(&format!("Dictation failed: {error}"));
    }

    /// One notification per dictation: with Lemonade down every segment fails, and a notification
    /// each would be a stream of them while the person is still speaking.
    fn tell_once(&mut self, message: &str) {
        let told = self.live.as_ref().is_some_and(|live| live.told);
        if told {
            return;
        }
        if let Some(live) = self.live.as_mut() {
            live.told = true;
        }
        self.host.notify(message);
    }

    fn refresh_tray(&mut self) {
        let wanted = match &self.live {
            _ if self.failing => TrayState::Error,
            Some(live) if !live.ended => TrayState::Recording,
            Some(_) => TrayState::Transcribing,
            None => TrayState::Idle,
        };
        if wanted != self.tray {
            self.tray = wanted;
            self.host.set_tray(wanted);
        }
    }

    /// Quitting mid-dictation must not leave the microphone held.
    fn abandon_capture(&mut self) {
        if self.live.as_ref().is_some_and(|live| !live.ended) {
            self.host.close_capture();
        }
        self.live = None;
    }
}
