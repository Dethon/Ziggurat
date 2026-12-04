mod connection;
mod led;
mod playback;
mod preroll;
mod turn;
mod volume;

use super::*;
use crate::wyoming::codec::read_event;
use serde_json::json;
use std::sync::Arc;

fn cues() -> Cues {
    Cues::new(&Config::default()).unwrap()
}

fn pump() -> (PlaybackHandle, tokio::sync::mpsc::UnboundedReceiver<DrainDone>, AbortOnDrop) {
    let (handle, done_rx, task) = spawn_pump("cat >/dev/null", "cat >/dev/null");
    (handle, done_rx, AbortOnDrop(task))
}

// Distinguishable sinks, so a test can prove which one a stream opened.
fn pump_with(
    normal: &std::path::Path,
    alert: &std::path::Path,
) -> (PlaybackHandle, tokio::sync::mpsc::UnboundedReceiver<DrainDone>, AbortOnDrop) {
    let (handle, done_rx, task) = spawn_pump(
        &format!("cat >> {}", normal.display()),
        &format!("cat >> {}", alert.display()),
    );
    (handle, done_rx, AbortOnDrop(task))
}

fn frame_paths(tag: &str) -> (std::path::PathBuf, std::path::PathBuf) {
    let dir = std::env::temp_dir();
    let pid = std::process::id();
    let normal = dir.join(format!("nabu-sm-{tag}-normal-{pid}.raw"));
    let alert = dir.join(format!("nabu-sm-{tag}-alert-{pid}.raw"));
    let _ = std::fs::remove_file(&normal);
    let _ = std::fs::remove_file(&alert);
    (normal, alert)
}
