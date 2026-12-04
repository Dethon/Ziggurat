use super::*;

#[tokio::test]
async fn audio_start_marked_alert_routes_to_the_alert_sink() {
    let (normal, alert) = frame_paths("marked");
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump_with(&normal, &alert);
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let start = WyomingEvent::with_data(
        "audio-start",
        json!({"rate":22050,"width":2,"channels":1,"timestamp":0,"alert":true}),
    );
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let chunk = WyomingEvent { event_type: "audio-chunk".into(), data: None, payload: vec![9u8; 48] };
    handle_hub_event(chunk, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    done_rx.recv().await.unwrap();

    assert_eq!(std::fs::metadata(&alert).map(|m| m.len()).unwrap_or(0), 48);
    assert!(!normal.exists(), "an alert must not reach the voice sink");
    let _ = std::fs::remove_file(&normal);
    let _ = std::fs::remove_file(&alert);
}

// A pre-1.5 hub, and every ordinary reply, omits `alert`.
#[tokio::test]
async fn audio_start_without_the_alert_field_routes_to_the_normal_sink() {
    let (normal, alert) = frame_paths("unmarked");
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump_with(&normal, &alert);
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let start = WyomingEvent::with_data(
        "audio-start",
        json!({"rate":22050,"width":2,"channels":1,"timestamp":0}),
    );
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let chunk = WyomingEvent { event_type: "audio-chunk".into(), data: None, payload: vec![9u8; 48] };
    handle_hub_event(chunk, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    done_rx.recv().await.unwrap();

    assert_eq!(std::fs::metadata(&normal).map(|m| m.len()).unwrap_or(0), 48);
    assert!(!alert.exists(), "a reply must not reach the alert sink");
    let _ = std::fs::remove_file(&normal);
    let _ = std::fs::remove_file(&alert);
}

#[tokio::test]
async fn audio_start_with_a_non_boolean_alert_routes_to_the_normal_sink() {
    let (normal, alert) = frame_paths("garbage");
    let (mut a, _b) = tokio::io::duplex(4096);
    let c = cues();
    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (playback, mut done_rx, _pump) = pump_with(&normal, &alert);
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let start = WyomingEvent::with_data(
        "audio-start",
        json!({"rate":22050,"width":2,"channels":1,"timestamp":0,"alert":"yes"}),
    );
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let chunk = WyomingEvent { event_type: "audio-chunk".into(), data: None, payload: vec![9u8; 48] };
    handle_hub_event(chunk, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    done_rx.recv().await.unwrap();

    assert_eq!(std::fs::metadata(&normal).map(|m| m.len()).unwrap_or(0), 48);
    assert!(!alert.exists());
    let _ = std::fs::remove_file(&normal);
    let _ = std::fs::remove_file(&alert);
}

// The post-reply re-arm guarantee: blocking here would park the whole select! loop for the drain.
#[tokio::test]
async fn audio_stop_returns_before_player_drain_completes() {
    let (mut a, _b) = tokio::io::duplex(1 << 16);
    let c = cues();

    let (led_tx, _led_rx) = watch::channel(LedState::Idle);
    let vol = crate::volume::VolumeControl::new(None, None, None, 10);
    let (handle, mut done_rx, task) = spawn_pump("cat >/dev/null; sleep 1", "cat >/dev/null; sleep 1");
    let playback = handle;
    let _pump = AbortOnDrop(task);
    let ctx = Ctx { cues: &c, led: &led_tx, volume: &vol, playback: &playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Listening;

    let start = WyomingEvent::with_data("audio-start", json!({"rate":22050,"width":2,"channels":1}));
    handle_hub_event(start, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    let chunk = WyomingEvent::audio_chunk(22050, 2, 1, vec![0u8; 4410]);
    handle_hub_event(chunk, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();

    let stop = WyomingEvent::with_data("audio-stop", json!({"timestamp":0}));
    let t0 = std::time::Instant::now();
    handle_hub_event(stop, &mut mode, &mut phase, None, &mut a, &ctx).await.unwrap();
    assert!(
        t0.elapsed() < std::time::Duration::from_millis(500),
        "audio-stop must not block on the player drain (took {:?})",
        t0.elapsed()
    );
    let d = done_rx.recv().await.unwrap();
    assert_eq!(d.generation, playback.latest_generation());
    assert!(d.result.is_ok());
    assert!(t0.elapsed() >= std::time::Duration::from_millis(900), "drain really took the player's time");
}
