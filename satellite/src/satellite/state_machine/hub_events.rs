use super::turn::end_capture;
use super::{Ctx, Mode};
use crate::led::LedState;
use crate::wake::WakeDetector;
use crate::wyoming::WyomingEvent;
use tokio::io::AsyncWrite;
use tracing::{info, warn};

/// Peer-supplied fields are read defensively: a panic on this path drops the satellite mid-turn.
pub(super) async fn handle_hub_event<W: AsyncWrite + Unpin>(
    e: WyomingEvent,
    mode: &mut Mode,
    phase: &mut LedState,
    detector: Option<&mut WakeDetector>,
    wr: &mut W,
    ctx: &Ctx<'_>,
) -> anyhow::Result<()> {
    // Skip the per-frame audio-chunk flood (100+/s during a reply).
    if e.event_type != "audio-chunk" {
        tracing::debug!(event = %e.event_type, ?mode, "hub event");
    }
    match e.event_type.as_str() {
        "run-satellite" => info!("run-satellite: armed"),
        "transcript" => {
            if *mode == Mode::Streaming {
                end_capture(wr, mode, detector).await?;
                if let Some(pcm) = ctx.cues.done() { ctx.playback.cue(pcm); }
                // This event IS the hub's EndConversation (text always empty): the turn is over.
                let _ = ctx.led.send(LedState::Idle);
            }
        }
        // The hub endpointed the speech; it, not the satellite, closes the capture.
        "voice-stopped" => {
            if *mode == Mode::Streaming {
                *phase = LedState::Thinking;
                let _ = ctx.led.send(*phase);
            }
        }
        // The hub reopened the mic for a wake-free follow-up (protocol 1.6); the turn waits on the
        // user again. A pre-1.6 hub never sends it.
        "listening-started" => {
            if *mode == Mode::Streaming {
                *phase = LedState::Listening;
                let _ = ctx.led.send(*phase);
            }
        }
        // Arbitration loss: ends like transcript but silently, no done cue, because to the user
        // this satellite was never part of the conversation.
        "pause-satellite" => {
            if *mode == Mode::Streaming {
                end_capture(wr, mode, detector).await?;
                let _ = ctx.led.send(LedState::Idle);
            }
        }
        // Playback errors surface through DrainDone or the closed channel; commands here block
        // only on the bounded command channel, never on the device.
        "audio-start" => {
            // A hub-marked alert (timer/alarm) plays on the non-attenuated alert route; pre-1.5
            // hubs omit the field.
            let alert = e.data_obj().get("alert").and_then(|v| v.as_bool()).unwrap_or(false);
            ctx.playback.start(alert).await?;
            let _ = ctx.led.send(LedState::Speaking); // replies AND standalone announcements
        }
        "audio-chunk" => ctx.playback.pcm(e.payload).await?,
        "audio-stop" => {
            // The LED moves on DrainDone (apply_drain_done), at actual playback end.
            ctx.playback.stop().await?;
        }
        // Protocol 1.8. The hub sends intent, never numbers: the step size lives with the hardware.
        "speaker-volume" => {
            let action = e.data_obj().get("action").and_then(|v| v.as_str()).unwrap_or("").to_string();
            match action.as_str() {
                "up" | "down" => match ctx.volume.step(action == "up").await {
                    Ok(()) => { if let Some(pcm) = ctx.cues.volume() { ctx.playback.cue(pcm); } }
                    Err(e) => warn!("local volume step failed: {e:#}"),
                },
                "unmute" => match ctx.volume.set_user_mute(false).await {
                    Ok(()) => { if let Some(pcm) = ctx.cues.volume() { ctx.playback.cue(pcm); } }
                    Err(e) => warn!("local unmute failed: {e:#}"),
                },
                // Cue first, mute once it drained, or the mute silences its own confirmation.
                // Detached so a ~300 ms cue cannot stall mic forwarding on the select! loop.
                "mute" => {
                    let volume = ctx.volume.clone();
                    match ctx.cues.volume() {
                        Some(pcm) => {
                            let (tx, rx) = tokio::sync::oneshot::channel();
                            ctx.playback.cue_then(pcm, tx);
                            tokio::spawn(async move {
                                let _ = rx.await; // Err = cue dropped -> mute at once
                                if let Err(e) = volume.set_user_mute(true).await {
                                    warn!("local mute failed: {e:#}");
                                }
                            });
                        }
                        None => {
                            if let Err(e) = volume.set_user_mute(true).await {
                                warn!("local mute failed: {e:#}");
                            }
                        }
                    }
                }
                // An alarm rings even on a muted speaker: the sink unmutes WITHOUT clearing the
                // user's intent, so the release has something to restore. The hold lives in
                // VolumeControl and is idempotent; the hub re-sends it every round.
                "alert-hold" => {
                    if let Err(e) = ctx.volume.alert_hold().await {
                        warn!("alert unmute failed: {e:#}");
                    }
                }
                "alert-release" => {
                    if let Err(e) = ctx.volume.alert_release().await {
                        warn!("alert mute restore failed: {e:#}");
                    }
                }
                other => warn!("ignoring speaker-volume action {other}"),
            }
        }
        other => warn!("ignoring event {other}"),
    }
    Ok(())
}
