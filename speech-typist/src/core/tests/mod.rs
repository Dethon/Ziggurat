mod bindings;
mod dictation;
mod failures;
mod gate;
mod latched;
mod lifecycle;
mod prompts;
mod segments;

use std::sync::Arc;

use tokio::sync::mpsc;
use tokio::task::JoinHandle;

use crate::config::{Binding, Config, DictationConfig, DEFAULT_BINDING_KEY};
use crate::host::{
    Cue, DictationMode, HostEvent, InjectionMethod, KeyCode, TranscribeError, Transcript,
    TrayState,
};
use crate::testing::{Action, FakeHost};

use super::Session;

const SPANISH: KeyCode = DEFAULT_BINDING_KEY;
const ENGLISH: KeyCode = KeyCode(0x7D);
const RATE: u32 = 16_000;

/// Drives the core the way a real host would: events in, and everything observable recorded by
/// the fake host on the way out.
struct Driver {
    events: mpsc::Sender<HostEvent>,
    running: Option<JoinHandle<()>>,
}

impl Driver {
    fn start_with(host: Arc<FakeHost>, config: Config) -> Self {
        Self::start_session(host, Session::transient(config))
    }

    fn start_session(host: Arc<FakeHost>, session: Session) -> Self {
        let (events, rx) = mpsc::channel(256);
        let running = tokio::spawn(super::run(host, rx, session));
        Self { events, running: Some(running) }
    }

    async fn send(&self, event: HostEvent) {
        self.events.send(event).await.expect("core stopped listening");
    }

    async fn hold(&self, key: KeyCode, frames: &[Vec<i16>]) {
        self.send(HostEvent::BindingDown(key)).await;
        for frame in frames {
            self.send(HostEvent::Frame(frame.clone())).await;
        }
        self.send(HostEvent::BindingUp(key)).await;
    }

    /// One phrase from beginning to end, as a person does it in that mode.
    async fn dictate(&self, mode: DictationMode, key: KeyCode) {
        self.hold(key, &[speech(800)]).await;
        if mode == DictationMode::Latch {
            self.hold(key, &[]).await;
        }
    }

    async fn stop(mut self) {
        self.send(HostEvent::Quit).await;
        self.running.take().unwrap().await.expect("the core panicked");
    }
}

/// A frame of audio loud enough to count as speech, in the same i16 amplitude units the detector
/// thresholds are expressed in.
fn speech(ms: u32) -> Vec<i16> {
    tone(ms, 4_000)
}

fn silence(ms: u32) -> Vec<i16> {
    tone(ms, 20)
}

/// A square-ish wave rather than a constant, so RMS means what it means for real audio.
fn tone(ms: u32, amplitude: i16) -> Vec<i16> {
    tone_at(RATE, ms, amplitude)
}

fn tone_at(rate: u32, ms: u32, amplitude: i16) -> Vec<i16> {
    let samples = (rate as u64 * ms as u64 / 1000) as usize;
    (0..samples).map(|i| if i % 8 < 4 { amplitude } else { -amplitude }).collect()
}

fn one_spanish_binding() -> Config {
    Config { bindings: vec![Binding::default()], ..Config::default() }
}

/// Two phrases with a pause between them, which is what the detector cuts on.
fn two_phrases() -> Vec<Vec<i16>> {
    vec![speech(800), silence(600), speech(800)]
}

fn two_bindings() -> Config {
    Config {
        bindings: vec![
            Binding::default(),
            Binding { key: ENGLISH, language: "en".into(), vocabulary: String::new() },
        ],
        ..Config::default()
    }
}

fn typed_yet(actions: &[Action]) -> usize {
    actions.iter().filter(|a| matches!(a, Action::Injected { .. })).count()
}

/// A config file on disk, so learn mode has somewhere real to write back to.
struct ConfigFile(std::path::PathBuf);

impl ConfigFile {
    fn holding(contents: &str) -> Self {
        let path = std::env::temp_dir().join(format!(
            "speech-typist-learn-{}-{:?}.toml",
            std::process::id(),
            std::thread::current().id()
        ));
        std::fs::write(&path, contents).unwrap();
        Self(path)
    }

    fn contents(&self) -> String {
        std::fs::read_to_string(&self.0).unwrap()
    }
}

impl Drop for ConfigFile {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}
