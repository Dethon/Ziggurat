use super::preroll::WakeSignal;
use super::{Ctx, Mode};
use crate::led::LedState;
use crate::wake::WakeDetector;
use crate::wyoming::codec::write_event;
use crate::wyoming::WyomingEvent;
use serde_json::json;
use std::collections::VecDeque;
use tokio::io::AsyncWrite;

pub(super) async fn end_capture<W: AsyncWrite + Unpin>(
    wr: &mut W,
    mode: &mut Mode,
    detector: Option<&mut WakeDetector>,
) -> anyhow::Result<()> {
    write_event(wr, &WyomingEvent::with_data("audio-stop", json!({"timestamp":0}))).await?;
    *mode = Mode::Idle;
    if let Some(d) = detector { d.reset(); }
    Ok(())
}

/// Flushes the pre-roll before going live: the zero-lag guarantee, however fast the user speaks
/// or the hub opens its capture. `wake` is `None` for a button trigger.
pub(super) async fn start_turn<W: AsyncWrite + Unpin>(
    wr: &mut W, mode: &mut Mode, phase: &mut LedState, ctx: &Ctx<'_>,
    preroll: &mut VecDeque<Vec<u8>>, wake: Option<WakeSignal>,
    room: Option<f32>,
) -> anyhow::Result<()> {
    let mut data = match &wake {
        Some(w) => json!({ "source": "wake", "wake_rms": w.rms, "wake_score": w.score }),
        None => json!({ "source": "button" }),
    };
    // Protocol 1.7: the hub's gate cannot measure the room itself, its first frame is already the
    // turn. Omitted, never nulled, without a full idle window.
    if let (Some(rms), Some(obj)) = (room, data.as_object_mut()) {
        obj.insert("room_rms".into(), json!(rms));
    }
    write_event(wr, &WyomingEvent::with_data("run-pipeline", data)).await?;
    if let Some(pcm) = ctx.cues.awake() { ctx.playback.cue(pcm); }
    *phase = LedState::Listening;
    let _ = ctx.led.send(*phase);
    for chunk in preroll.drain(..) {
        write_event(wr, &WyomingEvent::audio_chunk(16000, 2, 1, chunk)).await?;
    }
    *mode = Mode::Streaming;
    Ok(())
}
