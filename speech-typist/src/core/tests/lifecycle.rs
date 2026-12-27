use super::*;

#[tokio::test]
async fn a_changed_window_discards_the_rest_and_types_nothing_into_the_new_one() {
    // Words in the wrong window (a terminal, a chat box, a game) are worse than missing words.
    let host = FakeHost::new();
    host.will_say("primera").will_say("segunda").will_say("tercera");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the first phrase to be typed", |a| typed_yet(a) == 1).await;

    host.move_to_window(2); // the person let go and clicked into something else
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_until("the discard", |a| a.iter().any(|x| matches!(x, Action::Notified(_)))).await;

    assert_eq!(host.injected(), ["primera"]);
    assert_eq!(host.notifications().len(), 1, "once, not once per remaining segment");
    driver.stop().await;
}

#[tokio::test]
async fn a_dictation_whose_key_up_never_arrives_ends_by_itself_and_closes_the_capture() {
    // A hook can lose a key-up to a remote desktop session or fast user switching.
    let host = FakeHost::new();
    host.will_say("y entonces me fui");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::Tick { at_ms: 0 }).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Tick { at_ms: 120_000 }).await;
    host.wait_for_idle().await;

    assert!(host.actions().contains(&Action::CaptureClosed));
    assert_eq!(host.injected(), ["y entonces me fui"], "what was said still arrives");
    driver.stop().await;
}

#[tokio::test]
async fn the_watchdog_leaves_a_dictation_that_is_merely_long_alone() {
    let host = FakeHost::new();
    host.will_say("sigo hablando");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::Tick { at_ms: 0 }).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Tick { at_ms: 119_000 }).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the phrase to be typed", |a| typed_yet(a) == 1).await;

    assert!(!host.actions().contains(&Action::CaptureClosed), "the key is still held");
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_for_idle().await;
    driver.stop().await;
}

#[tokio::test]
async fn a_second_binding_pressed_during_a_live_dictation_is_ignored() {
    // Two languages must never interleave into the same window.
    let host = FakeHost::new();
    host.will_say("en español");
    let driver = Driver::start_with(host.clone(), two_bindings());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingDown(ENGLISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingUp(ENGLISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_for_idle().await;

    let opens = host.actions().iter().filter(|a| **a == Action::CaptureOpened).count();
    assert_eq!(opens, 1, "the second binding opened a second capture");
    assert_eq!(host.sent()[0].language, "es", "the first dictation carried on undisturbed");
    assert_eq!(host.injected(), ["en español"]);
    assert_eq!(host.cues(), [Cue::Start], "a dictation being spoken is not interrupted by a sound");
    driver.stop().await;
}

#[tokio::test]
async fn a_key_pressed_while_the_last_dictation_is_still_being_written_is_answered_with_a_cue() {
    // Whoever presses it is about to speak to a microphone that is closed, and is looking at the
    // window the words go in rather than at the tray.
    for mode in [DictationMode::Hold, DictationMode::Latch] {
        for pressed in [SPANISH, ENGLISH] {
            let host = FakeHost::new();
            host.will_say("la primera").will_say("la segunda");
            host.stops_answering();
            let mut config = two_bindings();
            config.dictation.mode = mode;
            let driver = Driver::start_with(host.clone(), config);

            driver.dictate(mode, SPANISH).await;
            host.wait_until("the request", |a| a.iter().any(|x| matches!(x, Action::Sent(_)))).await;
            driver.send(HostEvent::BindingDown(pressed)).await;
            driver.send(HostEvent::BindingUp(pressed)).await;
            host.wait_until("the cue", |a| a.contains(&Action::Cue(Cue::NotTaken))).await;
            host.answers_again();
            host.wait_for_idle().await;

            driver.dictate(mode, pressed).await; // and once it is written, the key is taken again
            host.wait_until("the second dictation", |a| typed_yet(a) == 2).await;

            assert_eq!(host.cues(), [Cue::Start, Cue::NotTaken, Cue::Start], "{mode:?}");
            assert_eq!(host.injected(), ["la primera", "la segunda"]);
            driver.stop().await;
        }
    }
}

#[tokio::test]
async fn injection_is_told_which_key_is_still_being_held() {
    // A modifier binding would otherwise chord every character it types. Which keys are
    // modifiers is the host's knowledge, so it is handed the key rather than the answer.
    let host = FakeHost::new();
    host.will_say("mientras hablo").will_say("y al soltar");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the phrase typed mid-dictation", |a| typed_yet(a) == 1).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_for_idle().await;

    assert_eq!(
        host.held_during_injection(),
        [Some(SPANISH), None],
        "the key was still down for the first and released by the second"
    );
    driver.stop().await;
}
