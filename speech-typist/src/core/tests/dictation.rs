use super::*;

#[tokio::test]
async fn a_held_binding_becomes_typing_in_the_window_in_front() {
    let host = FakeHost::new();
    host.will_say("hola que tal");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(500)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["hola que tal"]);
    driver.stop().await;
}

#[tokio::test]
async fn the_capture_device_is_open_only_while_the_binding_is_held() {
    let host = FakeHost::new();
    host.will_say("hola");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(500)]).await;
    host.wait_for_idle().await;

    let opens = host.actions().iter().filter(|a| **a == Action::CaptureOpened).count();
    let closes = host.actions().iter().filter(|a| **a == Action::CaptureClosed).count();
    assert_eq!((opens, closes), (1, 1));
    driver.stop().await;
}

#[tokio::test]
async fn the_start_cue_means_speak_now_so_it_follows_the_device_opening() {
    let host = FakeHost::new();
    host.will_say("hola");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(500)]).await;
    host.wait_for_idle().await;

    let order: Vec<_> = host
        .actions()
        .into_iter()
        .filter(|a| matches!(a, Action::CaptureOpened | Action::Cue(Cue::Start)))
        .collect();
    assert_eq!(order, [Action::CaptureOpened, Action::Cue(Cue::Start)]);
    driver.stop().await;
}

#[tokio::test]
async fn cues_can_be_turned_off_without_giving_up_anything_else() {
    let host = FakeHost::new();
    host.will_say("hola");
    let mut config = one_spanish_binding();
    config.audio.cues.enabled = false;
    let driver = Driver::start_with(host.clone(), config);

    driver.hold(SPANISH, &[speech(500)]).await;
    host.wait_for_idle().await;

    assert!(!host.actions().iter().any(|a| matches!(a, Action::Cue(_))));
    assert_eq!(host.injected(), ["hola"]);
    driver.stop().await;
}

#[tokio::test]
async fn a_dictation_with_nothing_said_injects_nothing_and_is_not_an_error() {
    let host = FakeHost::new();
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[silence(1_500)]).await;
    host.wait_for_idle().await;

    assert!(host.injected().is_empty(), "injected: {:?}", host.injected());
    assert!(host.sent().is_empty(), "nothing should have been asked of Lemonade");
    assert!(host.notifications().is_empty());
    assert!(!host.tray_states().contains(&TrayState::Error));
    driver.stop().await;
}

#[tokio::test]
async fn the_wav_sent_declares_the_rate_the_device_opened_at() {
    let host = FakeHost::new();
    host.with_sample_rate(48_000).will_say("hola");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[tone_at(48_000, 500, 4_000)]).await;
    host.wait_for_idle().await;

    let wav = &host.sent()[0].wav;
    assert_eq!(&wav[0..4], b"RIFF");
    assert_eq!(u32::from_le_bytes(wav[24..28].try_into().unwrap()), 48_000);
    driver.stop().await;
}

#[tokio::test]
async fn a_key_that_is_not_bound_does_nothing_at_all() {
    let host = FakeHost::new();
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(KeyCode(0xFE), &[speech(500)]).await;
    driver.send(HostEvent::Tick { at_ms: 1 }).await;

    driver.stop().await;
    let after_startup: Vec<_> = host
        .actions()
        .into_iter()
        .filter(|a| !matches!(a, Action::Bindings(_) | Action::Mode(_)))
        .collect();
    assert!(after_startup.is_empty(), "recorded: {after_startup:?}");
}

#[tokio::test]
async fn synthetic_key_events_are_what_a_transcript_arrives_as_unless_told_otherwise() {
    let host = FakeHost::new();
    host.will_say("hola");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.injection_methods(), [InjectionMethod::Keys]);
    driver.stop().await;
}

#[tokio::test]
async fn the_config_switch_is_the_only_thing_that_chooses_clipboard_paste() {
    // Never auto-detected: the escape hatch only helps if a person knows when it is in use.
    let host = FakeHost::new();
    host.will_say("uno").will_say("dos");
    let mut config = one_spanish_binding();
    config.injection.method = InjectionMethod::ClipboardPaste;
    let driver = Driver::start_with(host.clone(), config);

    driver.hold(SPANISH, &two_phrases()).await;
    host.wait_for_idle().await;

    assert_eq!(
        host.injection_methods(),
        [InjectionMethod::ClipboardPaste, InjectionMethod::ClipboardPaste],
        "the method must not vary between segments or windows"
    );
    driver.stop().await;
}
