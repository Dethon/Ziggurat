use super::*;

#[tokio::test]
async fn every_segment_after_the_first_is_joined_with_exactly_one_space() {
    let host = FakeHost::new();
    host.will_say("  hola que tal  ").will_say("  todo bien  ");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &two_phrases()).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["hola que tal", " todo bien"]);
    driver.stop().await;
}

#[tokio::test]
async fn segments_are_asked_for_one_at_a_time_and_typed_strictly_in_order() {
    let host = FakeHost::new();
    host.will_say("uno").will_say("dos").will_say("tres");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver
        .hold(
            SPANISH,
            &[speech(800), silence(600), speech(800), silence(600), speech(800)],
        )
        .await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["uno", " dos", " tres"]);
    let steps: Vec<_> = host
        .actions()
        .into_iter()
        .filter(|a| matches!(a, Action::Sent(_) | Action::Injected { .. }))
        .map(|a| matches!(a, Action::Sent(_)))
        .collect();
    assert_eq!(steps, [true, false, true, false, true, false], "a request overlapped an injection");
    driver.stop().await;
}

#[tokio::test]
async fn a_monologue_with_no_pause_still_reads_onto_the_screen_in_order() {
    // Where the cut lands is the detector's test; this pins only what the core does with it.
    let host = FakeHost::new();
    host.will_say("primera parte").will_say("segunda parte").will_say("tercera parte");
    let mut config = one_spanish_binding();
    config.detector.max_segment_ms = 2_000;
    let driver = Driver::start_with(host.clone(), config);

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    for _ in 0..6 {
        driver.send(HostEvent::Frame(speech(1_000))).await;
    }
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_for_idle().await;

    let typed = host.injected();
    assert!(typed.len() >= 2, "an unbroken monologue was never cut: {typed:?}");
    assert_eq!(typed[0], "primera parte");
    assert!(typed[1..].iter().all(|t| t.starts_with(' ')), "the joining broke: {typed:?}");
    driver.stop().await;
}

#[tokio::test]
async fn words_arrive_while_the_key_is_still_held() {
    let host = FakeHost::new();
    host.will_say("primera frase");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.send(HostEvent::BindingDown(SPANISH)).await;
    driver.send(HostEvent::Frame(speech(800))).await;
    driver.send(HostEvent::Frame(silence(600))).await;
    host.wait_until("the first phrase to be typed", |actions| {
        actions.iter().any(|a| matches!(a, Action::Injected { .. }))
    })
    .await;

    assert!(
        !host.actions().contains(&Action::CaptureClosed),
        "the key was never released, so the microphone must still be open"
    );
    driver.send(HostEvent::BindingUp(SPANISH)).await;
    host.wait_for_idle().await;
    driver.stop().await;
}

#[tokio::test]
async fn nothing_but_the_surrounding_whitespace_is_rewritten() {
    // Whisper already punctuates and capitalises; a rewrite layer would fight it.
    let host = FakeHost::new();
    host.will_say(" ¿Qué tal, Ziggurat? Todo bien. ");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["¿Qué tal, Ziggurat? Todo bien."]);
    driver.stop().await;
}

#[tokio::test]
async fn typed_text_never_carries_a_character_that_could_submit_it() {
    // Enter in a chat box would send a half-finished message.
    let host = FakeHost::new();
    host.will_say("primera línea\r\nsegunda\tlínea\u{1b}");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.injected(), ["primera línea segunda línea"]);
    driver.stop().await;
}

#[tokio::test]
async fn a_dictation_that_only_ever_falls_silent_asks_nothing_of_lemonade() {
    let host = FakeHost::new();
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[silence(600), silence(600), silence(600)]).await;
    host.wait_for_idle().await;

    assert!(host.sent().is_empty());
    assert!(host.injected().is_empty());
    driver.stop().await;
}
