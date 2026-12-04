use super::*;

#[test]
fn ring_rms_excludes_the_detection_gap_chunks() {
    // 3 old chunks at amplitude 100 (the wake word), 3 newest silent (the gap).
    let loud: Vec<u8> = (0..1280).flat_map(|_| 100i16.to_le_bytes()).collect();
    let quiet: Vec<u8> = (0..1280).flat_map(|_| 0i16.to_le_bytes()).collect();
    let mut ring: VecDeque<Vec<u8>> = VecDeque::new();
    for _ in 0..3 { ring.push_back(loud.clone()); }
    for _ in 0..3 { ring.push_back(quiet.clone()); }
    let rms = ring_rms(&ring, 3);
    assert!((rms - 100.0).abs() < 0.01, "expected 100.0, got {rms}");
}

#[test]
fn ring_rms_on_short_ring_is_zero() {
    let ring: VecDeque<Vec<u8>> = VecDeque::from(vec![vec![0u8; 2560]; 2]);
    assert_eq!(ring_rms(&ring, 3), 0.0);
}

// Wakes fired out of a near-silent room: a high score on audio at the mic's idle floor.
#[test]
fn a_fire_quieter_than_the_floor_is_not_a_wake() {
    let quiet = WakeSignal { rms: 349.9, score: 0.97 };
    assert!(!quiet.audible(350.0), "a confident score does not rescue a silent trigger");
    assert!(WakeSignal { rms: 350.0, score: 0.51 }.audible(350.0), "the floor itself passes");
}

// A floor of 0 is the feature off, even for the 0.0 ring_rms reports on a ring shorter than the gap.
#[test]
fn a_zero_floor_admits_every_fire() {
    let ring: VecDeque<Vec<u8>> = VecDeque::from(vec![vec![0u8; 2560]; 2]);
    let silent = WakeSignal { rms: ring_rms(&ring, 3), score: 0.9 };
    assert!(silent.audible(0.0));
}

// Wake fires ~181 ms after the word ends; "ok nabu" then nothing must not dispatch "ok nabu".
#[tokio::test]
async fn wake_trim_keeps_only_the_detection_gap() {
    let mut preroll: VecDeque<Vec<u8>> = VecDeque::new();
    for i in 0..13 {
        preroll.push_back(vec![i as u8; 2560]); // 13 chunks ≈ the 1000 ms ring, oldest first
    }
    trim_preroll(&mut preroll, 3);
    assert_eq!(preroll.len(), 3);
    assert_eq!(preroll[0][0], 10);
    assert_eq!(preroll[2][0], 12);
}
