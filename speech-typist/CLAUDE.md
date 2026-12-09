# speech-typist

Windows tray program: hold a key, speak, and the words are typed into the window already in front. No agent, no messages, no history.

- **Standalone**, outside the .NET solution. `cargo test` must pass with no .NET built, no Windows and no Lemonade or network.
- **Same pinned toolchain** as the other crates (`rust-toolchain.toml`); never bump one alone.
- Type-check the Windows half from WSL: `cargo xwin check --target x86_64-pc-windows-msvc` (needs `cargo install cargo-xwin --locked`).
- `.cargo/config.toml`'s `/ignore:4099` is scoped to the static CRT's PDB noise; never widen it to `-A linker_messages`, which hides real link failures.
- Terms (`CONTEXT.md`): **dictation**, **segment**, **binding**, **injection**, **target window** — never chunk, utterance, recording, paste or send keys.

## Lemonade

- **It posts at Lemonade directly** (`docs/adr/0026`; read it before routing this through Ziggurat): no Lemonade, no typing, no fallback.
- **The model name must be the one Lemonade has pinned**: any other is refused `409 slots_pinned_error`. It is the tenant kit's `STT_MODEL` (the kit's `lemonade-speech` is the Lemonade it posts at), kept in step by hand. Prod answered `Whisper-Large-v3-Turbo-ES` on 2026-08-14; ask: `curl -s http://192.168.5.45:13305/api/v1/health | grep -o '"model_loaded":"[^"]*"'`.
- **The base URL is an IP address**: `ai370` has no DNS record, and Windows 11 26H2 (September 2026) stopped resolving it by NetBIOS/LLMNR, breaking every dictation. A test pins it.
- **The base URL ends `/v1`, not `/api/v1`**; the wrong one 404s only mid-sentence. A test pins it.
- The prompt cap drops the oldest words, since whisper.cpp's 224-token cap keeps the tail and would eat the vocabulary; same rule as `WhisperPromptBuilder.cs`.

## Invariants

- **`Host` (`src/host.rs`) is the only seam** between the platform-free core and the OS; never add a second.
- **The capture stream is prepared while idle**, stopped rather than dropped after each dictation: setting one up cost ~350 ms per press on an Arctis Nova Pro Wireless. Unobserved: whether Windows' mic indicator stays off for a stopped stream — revisit if not.
- **No window that can take focus**, or injection into the window underneath breaks. The hidden top-level window exists only for `TaskbarCreated`; without it an Explorer restart left the typist iconless and unquittable for two weeks.
- **The keyboard hook never blocks**: Windows silently removes a slow hook. The core has its own thread so the message loop keeps pumping.
- The binding key is swallowed for its whole hold, key-up and auto-repeat included; other keys still reach the window.
- **The watchdog is held-mode only** and required there (a lost key-up holds the mic forever); a latched dictation has no cap.
- **A dictation keeps the mode it began under**, even if the tray switches mid-dictation.
- **Held: a changed window abandons the rest. Latched: each transcript goes to whatever window is in front.**
- **Injected text never submits**: line breaks and tabs become spaces, other control characters are dropped.
- **The quality gate fails open**: no or malformed signal types the words.
- **The core is the config's only writer**, in place with `toml_edit` to keep the commented defaults; the tray draws only what the core announced.
- **No logging, on purpose**: there is no console. Decide where a log would be read before adding one.
