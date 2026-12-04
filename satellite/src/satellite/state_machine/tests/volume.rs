use super::*;

// The probe volume control records its wpctl calls instead of running them.
struct VolFixture {
    log: Arc<std::sync::Mutex<Vec<String>>>,
    vol: Arc<crate::volume::VolumeControl>,
    cues: Cues,
    led: watch::Sender<LedState>,
    // Held so the watch channel stays open: a dropped receiver fails led.send.
    _led_rx: watch::Receiver<LedState>,
}

fn vol_fixture() -> VolFixture {
    let (log, vol) = crate::volume::VolumeControl::probe_pair(10);
    let (led, led_rx) = watch::channel(LedState::Idle);
    VolFixture { log, vol, cues: cues(), led, _led_rx: led_rx }
}

async fn feed(f: &VolFixture, playback: &PlaybackHandle, action: &str) {
    feed_data(f, playback, json!({ "action": action })).await;
}

// An arbitrary `data` payload, to cover the defensive read itself (missing key / wrong type).
async fn feed_data(f: &VolFixture, playback: &PlaybackHandle, data: serde_json::Value) {
    let (mut a, _b) = tokio::io::duplex(4096);
    let ctx = Ctx { cues: &f.cues, led: &f.led, volume: &f.vol, playback };
    let mut mode = Mode::Idle;
    let mut phase = LedState::Idle;
    let event = WyomingEvent::with_data("speaker-volume", data);
    handle_hub_event(event, &mut mode, &mut phase, None, &mut a, &ctx)
        .await
        .unwrap();
}

// Polls: the mute lands in a detached task once the confirmation cue has drained.
async fn wait_for_mute(vol: &Arc<crate::volume::VolumeControl>, expected: bool) {
    for _ in 0..200 {
        if vol.user_muted() == expected {
            return;
        }
        tokio::time::sleep(std::time::Duration::from_millis(10)).await;
    }
    panic!("mute never became {expected}");
}

#[tokio::test]
async fn speaker_volume_mute_then_unmute_tracks_the_users_intent() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed(&f, &playback, "mute").await;
    wait_for_mute(&f.vol, true).await;

    feed(&f, &playback, "unmute").await;
    assert!(!f.vol.user_muted());

    let calls = f.log.lock().unwrap().clone();
    assert!(calls.iter().any(|c| c.contains("set-mute") && c.ends_with('1')), "got {calls:?}");
    assert!(calls.iter().any(|c| c.contains("set-mute") && c.ends_with('0')), "got {calls:?}");
}

// The probe's canned read is 0.65 (−11.2 dB, snapping to the −10.2 dB grid point), so a step
// up writes −5.1 dB and a step down −15.3 dB: the equal-dB grid, not a relative % bump.
#[tokio::test]
async fn speaker_volume_up_and_down_step_the_sink() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed(&f, &playback, "up").await;
    feed(&f, &playback, "down").await;

    let calls = f.log.lock().unwrap().clone();
    assert_eq!(calls.len(), 2, "got {calls:?}");
    assert!(calls[0].contains("set-volume") && calls[0].ends_with("0.8222"), "got {}", calls[0]);
    assert!(calls[1].contains("set-volume") && calls[1].ends_with("0.5559"), "got {}", calls[1]);
}

#[tokio::test]
async fn alert_hold_unmutes_and_release_restores_the_users_mute() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    f.vol.set_user_mute(true).await.unwrap();
    f.log.lock().unwrap().clear();

    feed(&f, &playback, "alert-hold").await;
    assert!(f.vol.user_muted(), "the hold must not clear the user's intent");
    assert!(f.vol.alert_held());
    assert!(
        f.log.lock().unwrap().last().unwrap().ends_with('0'),
        "the sink is unmuted for the ring"
    );

    feed(&f, &playback, "alert-release").await;
    assert!(!f.vol.alert_held());
    assert!(
        f.log.lock().unwrap().last().unwrap().ends_with('1'),
        "the user's mute comes back after the alarm"
    );
}

#[tokio::test]
async fn mute_during_an_alert_hold_is_deferred_until_the_release() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed(&f, &playback, "alert-hold").await;
    f.log.lock().unwrap().clear();

    feed(&f, &playback, "mute").await;
    wait_for_mute(&f.vol, true).await;
    tokio::time::sleep(std::time::Duration::from_millis(50)).await;
    assert!(
        f.log.lock().unwrap().is_empty(),
        "a deferred mute must not touch the sink while an alarm rings: {:?}",
        f.log.lock().unwrap()
    );

    feed(&f, &playback, "alert-release").await;
    let calls = f.log.lock().unwrap().clone();
    assert_eq!(calls, vec!["wpctl set-mute SINK 1".to_string()], "the mute lands on the release");
}

// A hub dying mid-alarm with a deferred mute outstanding: teardown applies the user's mute.
#[tokio::test]
async fn dropping_the_hold_guard_restores_the_users_intent() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed(&f, &playback, "alert-hold").await;
    feed(&f, &playback, "mute").await;
    wait_for_mute(&f.vol, true).await;
    f.log.lock().unwrap().clear();

    drop(HoldGuard { volume: f.vol.clone() });

    let calls = f.log.lock().unwrap().clone();
    assert_eq!(calls, vec!["wpctl set-mute SINK 1".to_string()], "teardown applies the user's mute");
}

#[tokio::test]
async fn alert_release_without_a_hold_is_a_no_op() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed(&f, &playback, "alert-release").await;

    assert!(f.log.lock().unwrap().is_empty(), "a release with no hold must write nothing");
}

// A newer hub must never be able to drop an older satellite's connection.
#[tokio::test]
async fn unknown_speaker_volume_action_is_ignored() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed(&f, &playback, "teleport").await;

    assert!(f.log.lock().unwrap().is_empty());
    assert!(!f.vol.user_muted());
}

#[tokio::test]
async fn speaker_volume_event_missing_the_action_key_is_ignored() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed_data(&f, &playback, json!({})).await;

    assert!(f.log.lock().unwrap().is_empty());
    assert!(!f.vol.user_muted());
}

#[tokio::test]
async fn speaker_volume_event_with_a_non_string_action_is_ignored() {
    let f = vol_fixture();
    let (playback, _done_rx, _pump) = pump();

    feed_data(&f, &playback, json!({ "action": 5 })).await;

    assert!(f.log.lock().unwrap().is_empty());
    assert!(!f.vol.user_muted());
}
