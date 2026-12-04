use super::*;

#[tokio::test]
async fn wake_turn_sends_run_pipeline_with_wake_metadata() {
    let (mut a, b) = tokio::io::duplex(1 << 16);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();

    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll,
        Some(WakeSignal { rms: 123.5, score: 0.87 }), None).await.unwrap();

    let mut buf = BufReader::new(b);
    let e = read_event_buffered(&mut buf).await.unwrap().unwrap();
    assert_eq!(e.event_type, "run-pipeline");
    let data = e.data_obj();
    assert_eq!(data["source"], serde_json::json!("wake"));
    assert!((data["wake_rms"].as_f64().unwrap() - 123.5).abs() < 0.01);
    assert!((data["wake_score"].as_f64().unwrap() - 0.87).abs() < 0.001);
}

#[tokio::test]
async fn turn_reports_the_room_level_measured_while_idle() {
    let (mut a, b) = tokio::io::duplex(1 << 16);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();

    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll,
        Some(WakeSignal { rms: 123.5, score: 0.87 }), Some(64.5)).await.unwrap();

    let mut buf = BufReader::new(b);
    let e = read_event_buffered(&mut buf).await.unwrap().unwrap();
    let data = e.data_obj();
    assert!((data["room_rms"].as_f64().unwrap() - 64.5).abs() < 0.01);
}

#[tokio::test]
async fn turn_without_a_room_measurement_omits_the_field() {
    let (mut a, b) = tokio::io::duplex(1 << 16);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();

    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll,
        Some(WakeSignal { rms: 123.5, score: 0.87 }), None).await.unwrap();

    let mut buf = BufReader::new(b);
    let e = read_event_buffered(&mut buf).await.unwrap().unwrap();
    assert!(!e.data_obj().contains_key("room_rms"));
}

#[tokio::test]
async fn button_turn_sends_run_pipeline_with_button_source() {
    let (mut a, b) = tokio::io::duplex(1 << 16);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();

    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll, None, None).await.unwrap();

    let mut buf = BufReader::new(b);
    let e = read_event_buffered(&mut buf).await.unwrap().unwrap();
    assert_eq!(e.event_type, "run-pipeline");
    let data = e.data_obj();
    assert_eq!(data["source"], serde_json::json!("button"));
    assert!(!data.contains_key("wake_rms"));
}

// The zero-lag guarantee: the whole pre-roll follows run-pipeline, before any live audio.
#[tokio::test]
async fn start_turn_flushes_preroll_before_streaming() {
    let (mut a, b) = tokio::io::duplex(1 << 16);
    let c = cues();

    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();
    for _ in 0..5 { preroll.push_back(vec![0u8; 2560]); }

    start_turn(&mut a, &mut mode, &mut phase, &ctx, &mut preroll, None, None).await.unwrap();

    assert_eq!(mode, Mode::Streaming);
    assert!(preroll.is_empty(), "pre-roll must be drained on trigger");
    // One persistent BufReader: read_event re-wraps per call and would drop read-ahead
    // bytes between sequential reads (see codec.rs note) — use the buffered reader here.
    let mut buf = BufReader::new(b);
    assert_eq!(read_event_buffered(&mut buf).await.unwrap().unwrap().event_type, "run-pipeline");
    for _ in 0..5 {
        assert_eq!(read_event_buffered(&mut buf).await.unwrap().unwrap().event_type, "audio-chunk");
    }
}

#[tokio::test]
async fn transcript_ends_turn_with_audio_stop_and_rearms() {
    let (mut a, mut b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Streaming;
    let mut phase = LedState::Listening;
    let e = WyomingEvent::with_data("transcript", json!({"text":"hi"}));
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(mode, Mode::Idle);
    assert_eq!(read_event(&mut b).await.unwrap().unwrap().event_type, "audio-stop");
}

#[tokio::test]
async fn transcript_while_idle_is_a_noop() {
    let (mut a, b) = tokio::io::duplex(4096);
    let c = cues();

    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;
    let e = WyomingEvent::with_data("transcript", json!({"text":"stale"}));
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert_eq!(mode, Mode::Idle);
    drop(a);
    let mut buf = tokio::io::BufReader::new(b);
    assert!(crate::wyoming::codec::read_event_buffered(&mut buf).await.unwrap().is_none());
}

#[tokio::test]
async fn pause_satellite_ends_streaming_silently_and_rearms() {
    let (mut a, mut b) = tokio::io::duplex(4096);
    let c = cues();
    let (led_tx, mut led_rx) = watch::channel(LedState::Listening);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Streaming;
    let mut phase = LedState::Listening;

    let e = WyomingEvent::new("pause-satellite");
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();

    assert_eq!(mode, Mode::Idle);
    assert_eq!(read_event(&mut b).await.unwrap().unwrap().event_type, "audio-stop");
    assert_eq!(*led_rx.borrow_and_update(), LedState::Idle, "silent abort goes dark, not Thinking");
}

#[tokio::test]
async fn pause_satellite_while_idle_is_a_noop() {
    let (mut a, b) = tokio::io::duplex(4096);
    let c = cues();
    let (led_tx, led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, _done_rx, _pump) = pump();
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let e = WyomingEvent::new("pause-satellite");
    handle_hub_event(e, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();

    assert_eq!(mode, Mode::Idle);
    assert!(!led_rx.has_changed().unwrap());
    drop(a);
    let mut buf = tokio::io::BufReader::new(b);
    assert!(crate::wyoming::codec::read_event_buffered(&mut buf).await.unwrap().is_none());
}
