# speech-typist

Windows tray program: hold a key, speak, and the words are typed into the window already in front. No agent, no messages, no history.

- `cargo test` must pass with no .NET built, no Windows and no Lemonade or network.
- Type-check the Windows half from WSL: `cargo xwin check --target x86_64-pc-windows-msvc` (needs `cargo install cargo-xwin --locked`).
- `.cargo/config.toml`'s `/ignore:4099` is never widened to `-A linker_messages`, which hides real link failures.
- Terms (`CONTEXT.md`): **dictation**, **segment**, **binding**, **injection**, **target window**.

## Lemonade

- **It posts at Lemonade directly** (`docs/adr/0026`; read it before routing this through Ziggurat): no Lemonade, no typing, no fallback.
- **The model name must be the one Lemonade has pinned** (else `409 slots_pinned_error`): the tenant kit's `STT_MODEL`, kept in step by hand. Ask: `curl -s http://192.168.5.45:13305/api/v1/health | grep -o '"model_loaded":"[^"]*"'`.
- **The base URL is an IP address ending `/v1`, not `/api/v1`**: `ai370` has no DNS record, and Windows 11 26H2 stopped resolving it.
- The prompt cap drops the oldest words; same rule as `WhisperPromptBuilder.cs`.

## Invariants

- **`Host` (`src/host.rs`) is the only seam** between the platform-free core and the OS; never add a second.
- The capture stream is stopped, not dropped, between dictations. Unobserved: whether Windows' mic indicator stays off for a stopped stream.
- **No window that can take focus**, or injection breaks. The hidden top-level window exists only for `TaskbarCreated`: without it an Explorer restart leaves the typist iconless and unquittable.
- **The keyboard hook never blocks**: Windows silently removes a slow hook.
- **The watchdog is held-mode only** and required there (a lost key-up holds the mic forever); a latched dictation has no cap.
- **Held: a changed window abandons the rest. Latched: each transcript goes to whatever window is in front.**
- **Injected text never submits**, and **the quality gate fails open**.
- **The core is the config's only writer**, in place with `toml_edit` to keep the commented defaults.
- **No logging, on purpose**: there is no console. Decide where a log would be read before adding one.
