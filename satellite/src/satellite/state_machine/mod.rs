//! One hub connection: the pumps, the select! loop and the Idle/Streaming mode.
//! - `preroll.rs`: the pre-roll ring and the wake signal measured off it.
//! - `turn.rs`: opening and closing a turn on the wire.
//! - `hub_events.rs`: the reaction to each hub event.
//! - `tests/`: fixtures (`tests/mod.rs`) and tests by concern.

mod hub_events;
mod preroll;
mod turn;

#[cfg(test)]
mod tests;

use crate::audio::capture::{bytes_to_samples, MicCapture};
use crate::audio::cues::Cues;
use crate::audio::playback::{spawn_pump, DrainDone, PlaybackHandle};
use crate::audio::room::RoomLevel;
use crate::config::Config;
use crate::gpio;
use crate::led::{self, LedState};
use crate::wake::{WakeDetector, WakeModels};
use crate::wyoming::codec::{read_event_buffered, write_event};
use crate::wyoming::WyomingEvent;
use hub_events::handle_hub_event;
use preroll::{push_preroll, ring_rms, trim_preroll, WakeSignal};
use std::collections::VecDeque;
use tokio::io::BufReader;
use tokio::net::tcp::{OwnedReadHalf, OwnedWriteHalf};
use tokio::sync::{mpsc, watch};
use tracing::{info, warn};
use turn::start_turn;

/// Matches the hub's floor smoothing (TV dialog's 100-400 ms lulls must not read as a quiet room)
/// and its FloorWindowMs, so both ends of the wire describe the background the same way.
const ROOM_SMOOTHING_MS: usize = 480;
const ROOM_WINDOW_MS: usize = 3000;

#[derive(PartialEq, Clone, Copy, Debug)]
enum Mode { Idle, Streaming }

/// Pump tasks never outlive run_connection, on any exit path or the supersede abort: the mic
/// pump owns MicCapture, whose kill_on_drop must reap arecord before the next connection.
struct AbortOnDrop(tokio::task::JoinHandle<()>);
impl Drop for AbortOnDrop {
    fn drop(&mut self) { self.0.abort(); }
}

/// Per-connection context for the event handlers, bundled for clippy's argument limit.
struct Ctx<'a> {
    cues: &'a Cues,
    led: &'a watch::Sender<LedState>,
    /// Process-scoped: the alert hold and the user's mute must survive a hub reconnect mid-alarm.
    volume: &'a std::sync::Arc<crate::volume::VolumeControl>,
    /// Shared, never exclusively borrowed: every method takes `&self` (the generation is atomic).
    playback: &'a PlaybackHandle,
}

/// Ends an alert hold if the connection dies mid-alarm, restoring the user's intent (audible, or
/// the mute the hold deferred). Drop cannot await: a detached wpctl, like music.rs's DuckGuard.
struct HoldGuard {
    volume: std::sync::Arc<crate::volume::VolumeControl>,
}

impl Drop for HoldGuard {
    fn drop(&mut self) {
        self.volume.release_hold_detached();
    }
}

pub async fn run_connection(
    reader: OwnedReadHalf, writer: OwnedWriteHalf, cfg: Config, models: Option<WakeModels>,
    volume: std::sync::Arc<crate::volume::VolumeControl>,
) -> anyhow::Result<()> {
    let mut wr = writer;
    let mic = MicCapture::spawn(&cfg.mic_command)?;
    let mut detector =
        models.as_ref().map(|m| WakeDetector::new(m, cfg.detector.clone())).transpose()?;
    let cues = Cues::new(&cfg)?;

    // Pump tasks, because select! drops losing futures: a half-read hub event makes the next read
    // parse PCM as a header ("stream did not contain valid UTF-8"); a half-read mic chunk misaligns
    // the i16 stream. Bounded channels keep backpressure on the socket and the arecord pipe.
    let (hub_tx, mut hub_rx) = mpsc::channel::<anyhow::Result<WyomingEvent>>(16);
    let _hub_pump = AbortOnDrop(tokio::spawn(async move {
        // 32 KiB (vs the 8 KiB default): TTS receive bursts at 100+ frames/s; a bigger read
        // buffer quarters the read syscalls while the loop competes with playback for CPU.
        let mut buf = BufReader::with_capacity(32 * 1024, reader);
        loop {
            match read_event_buffered(&mut buf).await {
                Ok(Some(e)) => {
                    if hub_tx.send(Ok(e)).await.is_err() { break; } // main loop gone
                }
                Ok(None) => break, // clean EOF -> drop tx -> recv() yields None
                Err(e) => { let _ = hub_tx.send(Err(e)).await; break; }
            }
        }
    }));
    let (mic_tx, mut mic_rx) = mpsc::channel::<anyhow::Result<Vec<u8>>>(8);
    let _mic_pump = AbortOnDrop(tokio::spawn(async move {
        let mut mic = mic;
        loop {
            match mic.next_chunk().await {
                Ok(Some(samples)) => {
                    if mic_tx.send(Ok(samples)).await.is_err() { break; }
                }
                Ok(None) => break,
                Err(e) => { let _ = mic_tx.send(Err(e)).await; break; }
            }
        }
    }));

    // Claimed per connection. An empty receiver (sender dropped) disables the select! arm.
    let (_button_guard, mut button_rx) = match gpio::spawn_button(&cfg.button) {
        Ok(Some((g, rx))) => (Some(g), rx),
        Ok(None) => (None, mpsc::channel(1).1),
        Err(e) => { warn!("button unavailable: {e:#}"); (None, mpsc::channel(1).1) }
    };

    // Claimed per connection too: guard drop aborts the render task, whose backend goes dark.
    let (led_tx, led_rx) = watch::channel(LedState::Idle);
    let duck_rx = led_tx.subscribe();
    let _led_guard = led::spawn_led(&cfg.led, led_rx);
    let _duck_guard = crate::music::spawn_duck(
        duck_rx,
        cfg.music_mixer.clone(),
        cfg.music_card.clone(),
        cfg.duck_percent,
        std::time::Duration::from_millis(cfg.music_restore_grace_ms),
    );
    // The ≈0.5-2 s drain after every reply runs in the pump, so wake/button re-arm and mic
    // forwarding stay live during it.
    let (playback, mut playback_done, pump_task) =
        spawn_pump(&cfg.snd_command, &cfg.alert_snd_command);
    let _playback_pump = AbortOnDrop(pump_task);
    let ctx = Ctx { cues: &cues, led: &led_tx, volume: &volume, playback: &playback };
    // A local, so `?` exits and the supersede abort both drop it.
    let _hold_guard = HoldGuard { volume: volume.clone() };

    // The last `preroll_chunks()` idle mic chunks, so a request spoken right after the trigger
    // is never clipped.
    let preroll_cap = cfg.preroll_chunks();
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::with_capacity(preroll_cap + 1);

    // What silence sounds like in this room, reported on every trigger: the hub cannot know.
    let mut room = RoomLevel::new(ROOM_SMOOTHING_MS, ROOM_WINDOW_MS);

    let mut mode = Mode::Idle;
    // The turn's LED phase between playback streams: Listening while capturing the user, Thinking
    // once the hub endpointed. Read only while Streaming; start_turn re-seeds it every turn.
    let mut phase = LedState::Listening;

    loop {
        tokio::select! {
            ev = hub_rx.recv() => match ev {
                None => { info!("hub disconnected"); break; }
                Some(Err(e)) => return Err(e),
                Some(Ok(e)) => handle_hub_event(e, &mut mode, &mut phase, detector.as_mut(), &mut wr, &ctx).await?,
            },
            done = playback_done.recv() => match done {
                None => anyhow::bail!("playback pump terminated"),
                Some(d) => apply_drain_done(d, playback.latest_generation(), mode, phase, ctx.led)?,
            },
            chunk = mic_rx.recv() => match chunk {
                None => { warn!("mic stream ended"); break; }
                Some(Err(e)) => return Err(e),
                Some(Ok(bytes)) => match mode {
                    Mode::Idle => {
                        // Decoded before the ring takes ownership (no clone); the room
                        // measurement needs it even with --no-wake.
                        let samples = bytes_to_samples(&bytes);
                        room.push(&samples);
                        let samples = detector.is_some().then_some(samples);
                        push_preroll(&mut preroll, bytes, preroll_cap);
                        if let (Some(d), Some(samples)) = (detector.as_mut(), samples) {
                            let t0 = std::time::Instant::now();
                            let fired = d.push_chunk(&samples);
                            // on-device budget check: must stay well under the 80 ms chunk cadence
                            tracing::debug!(us = t0.elapsed().as_micros() as u64, "wake inference");
                            if let Some(score) = fired {
                                // ring_rms BEFORE trim_preroll: the trim drops exactly the
                                // wake-word audio this measures.
                                let wake = WakeSignal { rms: ring_rms(&preroll, cfg.wake_preroll_chunks()), score };
                                if wake.audible(cfg.wake_min_rms) {
                                    info!("wake word detected");
                                    trim_preroll(&mut preroll, cfg.wake_preroll_chunks());
                                    let measured = room.rms();
                                    room.reset();
                                    start_turn(&mut wr, &mut mode, &mut phase, &ctx, &mut preroll,
                                        Some(wake), measured).await?;
                                } else {
                                    // Not a turn: ring and room keep describing idle audio. The
                                    // detector's own refractory stops the same sound re-firing.
                                    info!(score, rms = wake.rms, floor = cfg.wake_min_rms,
                                        "wake rejected: quieter than --wake-min-rms");
                                }
                            }
                        }
                    }
                    Mode::Streaming => {
                        write_event(&mut wr, &WyomingEvent::audio_chunk(16000, 2, 1, bytes)).await?;
                    }
                },
            },
            Some(()) = button_rx.recv() => {
                if mode == Mode::Idle {
                    info!("button pressed -> start turn");
                    if let Some(d) = detector.as_mut() { d.reset(); }
                    let measured = room.rms();
                    room.reset();
                    start_turn(&mut wr, &mut mode, &mut phase, &ctx, &mut preroll, None, measured).await?;
                }
            }
        }
    }
    Ok(())
}

/// A stream finished draining: mid-turn the ring returns to the turn's phase, otherwise it goes
/// dark. Playback failures stay connection-fatal: the hub redials and a fresh connection re-arms
/// everything, where carrying on would hide a dead audio device.
fn apply_drain_done(
    d: DrainDone, latest_generation: u64, mode: Mode, phase: LedState,
    led: &watch::Sender<LedState>,
) -> anyhow::Result<()> {
    d.result?;
    tracing::debug!(gen = d.generation, latest = latest_generation, ?mode, ?phase, "drain done");
    if d.generation == latest_generation {
        let _ = led.send(if mode == Mode::Streaming { phase } else { LedState::Idle });
    }
    Ok(())
}
