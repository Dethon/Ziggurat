---
paths:
  - "McpServerHomeAssistant/**"
  - "Domain/Tools/HomeAssistant/**"
  - "Domain/Prompts/Home*.cs"
  - "Domain/Prompts/Sections/home_assistant_guide.md"
  - "Domain/Prompts/Skills/home-*.md"
---

# Home Assistant

- **Voice alarms** are events on a Local Calendar (prod: `calendar.assistant_alarms`, never hard-coded) bridged to the announce endpoint **provisioned by hand** (`docs/home-assistant-bridges.md`).
- Prod keeps history 90 days (default 10; the API cannot say which) and adds `state_class` via `customize:` for `statistics`.
- **Offer only what HA carries out on that entity**: it enforces `supported_features` and `integration`, not `device_class`.
- **HA stamps everything in UTC**: every instant the mount shows goes through `HaDateTimeText.Stamp`. The seeded test container is UTC, so only a unit test pins this.
- Calendar date-times cross as the caller's strings. **Deliberately no update action**: delete plus create.
- Choice lists of an unavailable entity come from the registry or the config entry, **never live entities or a process memory** (a TV off at boot, a restart with the set off).
- **An action is confirmed by HA's answer, never by waiting for the device** (user's decision, 2026-12-02).
- Exec honours bash quoting and the prompt single-quotes JSON; keep both in step.
- Music Assistant: a podcast episode plays only by its exact uri (by title it silently plays the newest), and MA 2.9.9 reads a 0 `media_seek` as none, so keep the 0 → 1 s rewrite.

## Watches (ADR 0038)

- Only an `assistant_watch_<id>` automation with parsable metadata is a watch; the alarm bridge and blueprints stay untouchable. A failed listing fails retryably, never empty.
- **The automation's contract with the callback**: every prompt callback is `continue_on_error`; a `once` watch's `turn_off` is guarded on the callback's status `< 400` (a `rest_command` does not abort on an error status).
- **Spent** = off, fired, and last written armed: a refused fire stamps `last_triggered` on a watch that stays on.
- A watch on a person's glucose is Sugary's where Sugary serves `glucose-watches`; the two skill descriptions divide by subject.
