use super::*;

fn unreachable() -> Result<Transcript, TranscribeError> {
    Err(TranscribeError::Transport("connection refused".into()))
}

#[tokio::test]
async fn a_failed_request_is_retried_exactly_once() {
    let host = FakeHost::new();
    host.will_answer(unreachable()).will_say("a la segunda");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.sent().len(), 2, "one attempt and one retry");
    assert_eq!(host.injected(), ["a la segunda"]);
    driver.stop().await;
}

#[tokio::test]
async fn after_the_retry_fails_the_segment_is_dropped_and_the_ones_after_it_still_arrive() {
    let host = FakeHost::new();
    host.will_answer(unreachable())
        .will_answer(unreachable())
        .will_say("la segunda frase");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &two_phrases()).await;
    host.wait_until("the second phrase to be typed", |actions| {
        actions.iter().any(|a| matches!(a, Action::Injected { .. }))
    })
    .await;

    assert_eq!(host.sent().len(), 3, "two attempts at the first, one at the second");
    assert_eq!(host.injected(), ["la segunda frase"]);
    driver.stop().await;
}

#[tokio::test]
async fn lemonade_being_down_for_a_whole_dictation_says_so_exactly_once() {
    // One notification per failed segment would be a stream of them while the person speaks.
    let host = FakeHost::new();
    for _ in 0..8 {
        host.will_answer(unreachable());
    }
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver
        .hold(SPANISH, &[speech(800), silence(600), speech(800), silence(600), speech(800)])
        .await;
    host.wait_until("every segment to have failed", |actions| {
        actions.iter().filter(|a| matches!(a, Action::Sent(_))).count() == 6
    })
    .await;

    assert_eq!(host.notifications().len(), 1, "{:?}", host.notifications());
    driver.stop().await;
}

#[tokio::test]
async fn the_tray_says_broken_rather_than_leaving_a_dead_lemonade_looking_slow() {
    let host = FakeHost::new();
    host.will_answer(unreachable()).will_answer(unreachable());
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_until("the tray to show the failure", |actions| {
        actions.contains(&Action::Tray(TrayState::Error))
    })
    .await;

    driver.stop().await;
}

#[tokio::test]
async fn the_error_state_clears_on_the_next_transcript_with_no_manual_action() {
    let host = FakeHost::new();
    host.will_answer(unreachable()).will_answer(unreachable()).will_say("y ahora sí");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_until("the tray to show the failure", |actions| {
        actions.contains(&Action::Tray(TrayState::Error))
    })
    .await;
    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["y ahora sí"]);
    let last_error = host.tray_states().iter().rposition(|s| *s == TrayState::Error);
    let last_idle = host.tray_states().iter().rposition(|s| *s == TrayState::Idle);
    assert!(last_idle > last_error, "the tray was left broken: {:?}", host.tray_states());
    driver.stop().await;
}

#[tokio::test]
async fn a_microphone_that_will_not_open_says_so_and_starts_no_dictation() {
    // Another application holding the device exclusively, or a revoked microphone permission.
    let host = FakeHost::new();
    host.fail_capture_open("the device is in use");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_until("the failure to be reported", |a| {
        a.iter().any(|x| matches!(x, Action::Notified(_)))
    })
    .await;

    assert!(host.notifications()[0].contains("the device is in use"), "{:?}", host.notifications());
    assert!(host.sent().is_empty(), "nothing was captured, so nothing should have been sent");
    assert!(host.tray_states().contains(&TrayState::Error));
    driver.stop().await;
}

#[tokio::test]
async fn words_that_could_not_be_typed_are_reported_rather_than_lost_in_silence() {
    let host = FakeHost::new();
    host.will_say("esto no se pudo escribir");
    host.fail_injection("the window refused the input");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_until("the failure to be reported", |a| {
        a.iter().any(|x| matches!(x, Action::Notified(_)))
    })
    .await;

    assert!(host.injected().is_empty());
    assert_eq!(host.notifications().len(), 1);
    assert!(host.tray_states().contains(&TrayState::Error));
    driver.stop().await;
}
