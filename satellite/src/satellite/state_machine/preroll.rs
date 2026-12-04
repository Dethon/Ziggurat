use crate::audio::capture::bytes_to_samples;
use std::collections::VecDeque;

pub(super) fn push_preroll(buf: &mut VecDeque<Vec<u8>>, chunk: Vec<u8>, cap: usize) {
    buf.push_back(chunk);
    while buf.len() > cap { buf.pop_front(); }
}

/// Wake-path trim to the newest `keep` chunks (the detection gap). Button turns skip it: speech
/// may legitimately precede a press, so they flush the full ring.
pub(super) fn trim_preroll(buf: &mut VecDeque<Vec<u8>>, keep: usize) {
    while buf.len() > keep { buf.pop_front(); }
}

/// The wake word's loudness for hub arbitration: RMS in i16 units over the ring, excluding the
/// newest `exclude_newest` chunks (the detection gap after the word ends).
pub(super) fn ring_rms(buf: &VecDeque<Vec<u8>>, exclude_newest: usize) -> f32 {
    let take = buf.len().saturating_sub(exclude_newest);
    let (sum_sq, n) = buf.iter().take(take).fold((0f64, 0usize), |(s, n), bytes| {
        let samples = bytes_to_samples(bytes);
        (s + samples.iter().map(|&v| v as f64 * v as f64).sum::<f64>(), n + samples.len())
    });
    if n == 0 { 0.0 } else { (sum_sq / n as f64).sqrt() as f32 }
}

/// Reported on `run-pipeline` so the hub can arbitrate between satellites that heard one wake.
pub(super) struct WakeSignal {
    pub(super) rms: f32,
    pub(super) score: f32,
}

impl WakeSignal {
    /// Whether the audio the classifier fired on was loud enough to have been somebody speaking.
    /// The score cannot answer this: fires out of a near-silent room carry scores up to 0.98.
    pub(super) fn audible(&self, min_rms: f32) -> bool { self.rms >= min_rms }
}
