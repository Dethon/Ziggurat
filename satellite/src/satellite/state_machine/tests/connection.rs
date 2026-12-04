use super::*;

// select! cancellation safety: each frame arrives in two halves while the mic floods, so a read
// future dropped mid-event desyncs the stream almost surely within ~300 events.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn survives_fragmented_hub_frames_under_mic_flood() {
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();

    let cfg = Config {
        mic_command: "head -c 99999999 /dev/zero".into(),
        snd_command: "cat >/dev/null".into(),
        wake_enabled: false, // detector off: keeps the loop hot on raw I/O
        button: crate::config::ButtonConfig::None,
        led: crate::config::LedConfig::None, // no XVF3800 on USB in CI; keep the log clean
        ..Config::default()
    };
    let sat = tokio::spawn(async move {
        let (sock, _) = listener.accept().await.unwrap();
        let (r, w) = sock.into_split();
        run_connection(r, w, cfg, None, crate::volume::VolumeControl::new(None, None, None, 10)).await
    });

    let mut hub = tokio::net::TcpStream::connect(addr).await.unwrap();
    use tokio::io::AsyncWriteExt;
    // 0xAA is never a valid UTF-8 leading byte: a desynced reader reproduces the live error
    // ("stream did not contain valid UTF-8") instead of a JSON parse error.
    let payload = vec![0xAAu8; 1280];
    let data = json!({"rate":22050,"width":2,"channels":1});
    let body = serde_json::to_vec(&data).unwrap();
    let header = format!(
        "{{\"type\":\"audio-chunk\",\"data_length\":{},\"payload_length\":{}}}\n",
        body.len(),
        payload.len()
    );
    // Hub-side write errors are ignored: a desynced satellite tears the connection down, and
    // the failure that matters is its own error below.
    let hub_io = async {
        hub.write_all(b"{\"type\":\"run-satellite\"}\n").await?;
        hub.write_all(b"{\"type\":\"audio-start\",\"data\":{\"rate\":22050,\"width\":2,\"channels\":1}}\n").await?;
        for _ in 0..300 {
            hub.write_all(header.as_bytes()).await?;
            hub.write_all(&body).await?;
            hub.write_all(&payload[..600]).await?;
            hub.flush().await?;
            // A real sleep, not yield_now: with 2 workers a yield resumes before the satellite
            // polls mid-frame.
            tokio::time::sleep(std::time::Duration::from_millis(1)).await;
            hub.write_all(&payload[600..]).await?;
        }
        hub.write_all(b"{\"type\":\"audio-stop\",\"data\":{\"timestamp\":0}}\n").await?;
        hub.flush().await?;
        Ok::<(), std::io::Error>(())
    };
    let _ = hub_io.await;
    drop(hub); // clean EOF -> satellite loop should exit Ok

    let result = tokio::time::timeout(std::time::Duration::from_secs(30), sat)
        .await
        .expect("satellite loop hung")
        .unwrap();
    result.expect("connection must survive fragmented frames (no desync error)");
}
