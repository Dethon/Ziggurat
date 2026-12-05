use super::*;

fn latched() -> Config {
    Config {
        dictation: DictationConfig { mode: DictationMode::Latch },
        ..one_spanish_binding()
    }
}

#[tokio::test]
async fn latched_a_press_begins_and_the_next_press_of_the_same_key_ends_it() {
    let host = FakeHost::new();
    host.will_say("sin sujetar nada");
    let driver = Driver::start_with(host.clone(), latched());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await; // the finger comes off; nothing ends
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await; // and this is what ends it
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["sin sujetar nada"]);
    driver.stop().await;
}

#[tokio::test]
async fn latched_letting_go_of_the_key_ends_nothing_and_keeps_the_microphone_open() {
    let host = FakeHost::new();
    host.will_say("sigo hablando");
    let driver = Driver::start_with(host.clone(), latched());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the first phrase to be typed", |a| typed_yet(a) == 1).await;

    assert!(
        !host.actions().contains(&Action::CaptureClosed),
        "the key came up, but a latched dictation does not end there"
    );
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    host.wait_for_idle().await;
    driver.stop().await;
}

#[tokio::test]
async fn latched_another_binding_pressed_mid_dictation_is_still_ignored() {
    let host = FakeHost::new();
    host.will_say("en español");
    let mut config = latched();
    config.bindings = two_bindings().bindings;
    let driver = Driver::start_with(host.clone(), config);

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingDown(ENGLISH)).await; // must not end the Spanish dictation
    driver.send(HostEvent::BindingUp(ENGLISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    host.wait_for_idle().await;

    let opens = host.actions().iter().filter(|a| **a == Action::CaptureOpened).count();
    assert_eq!(opens, 1);
    assert_eq!(host.sent()[0].language, "es");
    assert_eq!(host.injected(), ["en español"]);
    driver.stop().await;
}

#[tokio::test]
async fn latched_injection_is_never_told_a_key_is_being_held() {
    // Nothing is held between the presses: releasing a modifier would release one not pressed.
    let host = FakeHost::new();
    host.will_say("uno").will_say("dos");
    let driver = Driver::start_with(host.clone(), latched());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    for frame in two_phrases() {
        driver.send(HostEvent::Frame(frame)).await;
    }
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    host.wait_for_idle().await;

    assert_eq!(host.held_during_injection(), [None, None]);
    driver.stop().await;
}

#[tokio::test]
async fn latched_a_changed_window_ends_nothing_and_the_words_follow_the_focus() {
    // The first text in a window gets no joining space: the segment it would join is in the
    // previous window.
    let host = FakeHost::new();
    host.will_say("primera").will_say("segunda");
    let driver = Driver::start_with(host.clone(), latched());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the first phrase to be typed", |a| typed_yet(a) == 1).await;

    host.move_to_window(2); // the person clicks into another window and keeps talking
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await; // and ends the dictation there
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["primera", "segunda"]);
    assert!(host.notifications().is_empty(), "nothing was dropped, so nothing is announced");
    driver.stop().await;
}

#[tokio::test]
async fn latched_a_dictation_runs_as_long_as_the_person_wants_and_only_a_press_ends_it() {
    let host = FakeHost::new();
    host.will_say("sigo aquí").will_say("y sigo");
    let driver = Driver::start_with(host.clone(), latched());

    driver.send(HostEvent::Tick { at_ms: 0 }).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the first phrase to be typed", |a| typed_yet(a) == 1).await;

    driver.send(HostEvent::Tick { at_ms: 3_600_000 }).await; // an hour in, still dictating
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the phrase spoken after it", |a| typed_yet(a) == 2).await;
    assert!(
        !host.actions().contains(&Action::CaptureClosed),
        "no key-up can be lost latched, so the watchdog has nothing to recover from"
    );

    driver.send(HostEvent::BindingDown(SPANISH)).await; // the press is the only thing that ends it
    host.wait_for_idle().await;
    assert!(host.actions().contains(&Action::CaptureClosed));
    assert_eq!(host.injected(), ["sigo aquí", " y sigo"]);
    driver.stop().await;
}

#[tokio::test]
async fn a_held_dictation_keeps_its_watchdog_when_the_tray_latches_mid_dictation() {
    let host = FakeHost::new();
    host.will_say("se perdió el key-up");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::Tick { at_ms: 0 }).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::DictationModeSet(DictationMode::Latch)).await;
    driver.send(HostEvent::Tick { at_ms: 120_000 }).await;
    host.wait_for_idle().await;

    assert!(host.actions().contains(&Action::CaptureClosed));
    assert_eq!(host.injected(), ["se perdió el key-up"]);
    driver.stop().await;
}

#[tokio::test]
async fn holding_is_still_the_default_and_still_ends_on_release() {
    let host = FakeHost::new();
    host.will_say("sujetando");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    assert_eq!(Config::default().dictation.mode, DictationMode::Hold);
    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["sujetando"]);
    driver.stop().await;
}

#[tokio::test]
async fn the_tray_is_told_which_mode_to_show_ticked_before_anything_else_happens() {
    let host = FakeHost::new();
    let driver = Driver::start_with(host.clone(), latched());

    host.wait_until("the mode to be announced", |a| {
        a.iter().any(|x| matches!(x, Action::Mode(_)))
    })
    .await;

    assert_eq!(host.announced_mode(), Some(DictationMode::Latch));
    driver.stop().await;
}

#[tokio::test]
async fn the_tray_can_switch_the_mode_and_the_next_dictation_uses_it() {
    let file = ConfigFile::holding("[dictation]\nmode = \"hold\"\n");
    let host = FakeHost::new();
    host.will_say("ya no hace falta sujetar");
    let session = Session {
        config: one_spanish_binding(),
        config_path: file.0.clone(),
        first_run: false,
    };
    let driver = Driver::start_session(host.clone(), session);

    driver.send(HostEvent::DictationModeSet(DictationMode::Latch)).await;
    host.wait_until("the new mode to be announced", |a| {
        a.iter().filter(|x| matches!(x, Action::Mode(_))).count() == 2
    })
    .await;

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::BindingDown(SPANISH)).await;
    host.wait_for_idle().await;

    assert_eq!(host.announced_mode(), Some(DictationMode::Latch));
    assert_eq!(host.injected(), ["ya no hace falta sujetar"]);
    assert!(file.contents().contains("latch"), "written: {}", file.contents());
    driver.stop().await;
}

#[tokio::test]
async fn switching_to_the_mode_already_in_use_changes_nothing_and_says_nothing() {
    let host = FakeHost::new();
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::DictationModeSet(DictationMode::Hold)).await;
    driver.send(HostEvent::Tick { at_ms: 1 }).await;
    driver.stop().await;

    assert!(host.notifications().is_empty(), "{:?}", host.notifications());
    assert_eq!(
        host.actions().iter().filter(|a| matches!(a, Action::Mode(_))).count(),
        1,
        "only the announcement made at startup"
    );
}
