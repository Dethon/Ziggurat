use super::*;

fn with_vocabulary(vocabulary: &str) -> Config {
    Config {
        bindings: vec![Binding { vocabulary: vocabulary.into(), ..Binding::default() }],
        ..Config::default()
    }
}

#[tokio::test]
async fn the_first_segment_carries_the_vocabulary_and_no_chained_text() {
    let host = FakeHost::new();
    host.will_say("hola Ziggurat");
    let driver = Driver::start_with(host.clone(), with_vocabulary("Ziggurat, Lemonade"));

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.sent()[0].prompt.as_deref(), Some("Ziggurat, Lemonade"));
    driver.stop().await;
}

#[tokio::test]
async fn each_later_segment_carries_the_vocabulary_and_then_what_was_just_said() {
    // What was said last goes after the vocabulary, nearest the audio being decoded.
    let host = FakeHost::new();
    host.will_say("estaba diciendo que").will_say("todo funciona");
    let driver = Driver::start_with(host.clone(), with_vocabulary("Ziggurat"));

    driver.hold(SPANISH, &two_phrases()).await;
    host.wait_for_idle().await;

    let prompts: Vec<_> = host.sent().iter().map(|r| r.prompt.clone()).collect();
    assert_eq!(
        prompts,
        [Some("Ziggurat".into()), Some("Ziggurat estaba diciendo que".into())]
    );
    driver.stop().await;
}

#[tokio::test]
async fn a_segment_that_produced_nothing_does_not_poison_the_chain_after_it() {
    let host = FakeHost::new();
    host.will_say("primera")
        .will_answer(Err(TranscribeError::Status { code: 500, detail: String::new() }))
        .will_answer(Err(TranscribeError::Status { code: 500, detail: String::new() }))
        .will_say("tercera");
    let driver = Driver::start_with(host.clone(), with_vocabulary("Ziggurat"));

    driver
        .hold(SPANISH, &[speech(800), silence(600), speech(800), silence(600), speech(800)])
        .await;
    host.wait_until("the third segment to be typed", |actions| {
        actions.iter().filter(|a| matches!(a, Action::Injected { .. })).count() == 2
    })
    .await;

    let prompts: Vec<_> = host.sent().iter().map(|r| r.prompt.clone()).collect();
    assert_eq!(
        prompts,
        [
            Some("Ziggurat".into()),
            Some("Ziggurat primera".into()), // the failing segment
            Some("Ziggurat primera".into()), // its one retry
            Some("Ziggurat primera".into()), // the segment after it, chained past the gap
        ]
    );
    assert_eq!(host.injected(), ["primera", " tercera"]);
    driver.stop().await;
}

#[tokio::test]
async fn a_binding_with_no_vocabulary_sends_no_prompt_on_its_first_segment() {
    let host = FakeHost::new();
    host.will_say("hola");
    let driver = Driver::start_with(host.clone(), one_spanish_binding());

    driver.hold(SPANISH, &[speech(800)]).await;
    host.wait_for_idle().await;

    assert_eq!(host.sent()[0].prompt, None);
    driver.stop().await;
}
