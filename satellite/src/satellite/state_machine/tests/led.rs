use super::*;

#[tokio::test]
async fn turn_lifecycle_publishes_led_states() {
    let (mut a, _b) = tokio::io::duplex(1 << 16);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();

    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll, None, None).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Listening);

    let voice_stopped = WyomingEvent::new("voice-stopped");
    handle_hub_event(voice_stopped, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Thinking);

    let transcript = WyomingEvent::with_data("transcript", json!({"text":"hi"}));
    handle_hub_event(transcript, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Idle, "transcript ends the turn -> ring goes dark");

    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Speaking);

    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let d = done_rx.recv().await.unwrap();
    apply_drain_done(d, playback.latest_generation(), mode, phase, &led_tx).unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Idle);
}

#[tokio::test]
async fn announcement_playback_publishes_speaking_then_idle() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Speaking);

    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let d = done_rx.recv().await.unwrap();
    apply_drain_done(d, playback.latest_generation(), mode, phase, &led_tx).unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Idle);
}

#[tokio::test]
async fn audio_stop_during_streaming_turn_keeps_led_listening() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    // A button turn begins while an announcement plays; then the announcement drains.
    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();
    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll, None, None).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Listening);

    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let d = done_rx.recv().await.unwrap();
    apply_drain_done(d, playback.latest_generation(), mode, phase, &led_tx).unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Listening, "LED must stay lit mid-turn");
}

#[tokio::test]
async fn stale_drain_completion_does_not_blank_led() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start.clone(), &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Speaking);

    let d = done_rx.recv().await.unwrap();
    assert_eq!(d.generation, 1, "completion belongs to the superseded stream");
    apply_drain_done(d, playback.latest_generation(), mode, phase, &led_tx).unwrap();
    assert!(!led_rx.has_changed().unwrap(), "stale drain must not blank the LED mid-Speaking");
}

#[tokio::test]
async fn stale_transcript_publishes_no_led_state() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let stale = WyomingEvent::with_data("transcript", json!({"text":"stale"}));
    handle_hub_event(stale, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert!(!led_rx.has_changed().unwrap(), "stale transcript must not touch the LED");
}

#[tokio::test]
async fn voice_stopped_during_streaming_publishes_thinking() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Streaming;
    let mut phase = LedState::Listening;

    let e = WyomingEvent::new("voice-stopped");
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();

    assert_eq!(mode, Mode::Streaming, "voice-stopped must not close the capture");
    assert_eq!(*led_rx.borrow_and_update(), LedState::Thinking);
}

// Answer, tool call, answer: one turn, several streams. Listening (the DoA look) in the gap would
// be wrong twice: the user waits on the agent, not the mic, and a silent DoA ring reads as dark.
#[tokio::test]
async fn drain_between_reply_segments_restores_thinking() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Streaming;
    let mut phase = LedState::Listening;

    let voice_stopped = WyomingEvent::new("voice-stopped");
    handle_hub_event(voice_stopped, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Thinking);

    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Speaking);

    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let d = done_rx.recv().await.unwrap();
    apply_drain_done(d, playback.latest_generation(), mode, phase, &led_tx).unwrap();
    assert_eq!(
        *led_rx.borrow_and_update(), LedState::Thinking,
        "a gap between reply segments is the agent thinking, not the mic listening"
    );
}

// The one moment the user can speak without the wake word; the ring must keep saying so when the
// follow-up chime drains right after.
#[tokio::test]
async fn listening_started_returns_the_ring_to_listening() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, mut led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Streaming;
    let mut phase = LedState::Listening;

    let voice_stopped = WyomingEvent::new("voice-stopped");
    handle_hub_event(voice_stopped, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Thinking);

    let listening = WyomingEvent::new("listening-started");
    handle_hub_event(listening, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(mode, Mode::Streaming, "the follow-up window must not touch the capture");
    assert_eq!(*led_rx.borrow_and_update(), LedState::Listening);

    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let d = done_rx.recv().await.unwrap();
    apply_drain_done(d, playback.latest_generation(), mode, phase, &led_tx).unwrap();
    assert_eq!(*led_rx.borrow_and_update(), LedState::Listening);
}

#[tokio::test]
async fn listening_started_while_idle_is_a_noop() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let e = WyomingEvent::new("listening-started");
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();

    assert_eq!(mode, Mode::Idle);
    assert!(!led_rx.has_changed().unwrap(), "stale listening-started must not touch the LED");
}

#[tokio::test]
async fn voice_stopped_while_idle_is_a_noop() {
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let e = WyomingEvent::new("voice-stopped");
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();

    assert_eq!(mode, Mode::Idle);
    assert!(!led_rx.has_changed().unwrap(), "stale voice-stopped must not touch the LED");
}
