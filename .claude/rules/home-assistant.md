---
paths:
  - "McpServerHomeAssistant/**"
  - "Domain/Tools/HomeAssistant/**"
  - "Domain/Prompts/HomeAssistantPrompt.cs"
  - "Domain/Prompts/Sections/home_assistant_guide.md"
  - "Domain/Prompts/HomeWatchesSkill.cs"
  - "Domain/Prompts/HomeAssistantSkill.cs"
  - "Domain/Prompts/Skills/home-watches.md"
  - "Domain/Prompts/Skills/home-assistant.md"
  - "Domain/Prompts/HomeAssistantSetupSummary.cs"
---

# Home Assistant

## Setup

HA runs in the tenant kit (`TenantKit/`) at `http://<host>:8123` (`LAN_BIND_ADDRESS`). First run:

1. Create the owner account through the browser onboarding.
2. Profile → **Security → Long-Lived Access Tokens** → create one.
3. Set `HOMEASSISTANT__TOKEN=...` in `TenantKit/.env`; restart the kit's `mcp-homeassistant`.
4. Roborock S8: Settings → Devices & Services → Add Integration → **Roborock** (`vacuum.<name>`).

- **Voice alarms** are events on a Local Calendar (prod: `calendar.assistant_alarms`, never hard-coded) bridged to the announce endpoint by a `rest_command` + automation **provisioned by hand** (`docs/home-assistant-bridges.md`).
- Prod keeps history 90 days (default 10; the API cannot say which) and adds `state_class` via `customize:` for `statistics`.
- Music Assistant runs `network_mode: host`: reach it over `host.docker.internal`.

## Home Assistant's behaviour

- **Offer only what HA carries out on that entity**: it enforces `supported_features` and `integration`, not `device_class` (a class's union gave a radiator an air conditioner's fan).
- `/api/services` lacks most descriptions: `--help` reads HA's translations.
- **HA stamps everything in UTC**: every instant the mount shows goes through `HaDateTimeText.Stamp`, and the skill says stamps are local — keep both in step. The seeded test container is UTC; only a unit test pins this.
- Calendar date-times cross as the caller's strings, never instants. **Deliberately no update action**: delete plus create.
- Choice lists of an unavailable entity come from the registry or the config entry, **never live entities** (a TV off at boot leaves its integration in `setup_retry`) and **never a process memory** (empty after every restart with the set off).
- Registry-hidden entities never enter the catalog.
- **An action is confirmed by HA's answer, never by waiting for the device** (user's decision, 2026-12-02).
- Exec honours bash quoting and the prompt single-quotes JSON; keep both in step.

## Music Assistant

- **A podcast episode plays only by its exact MA uri**: by title, `play_media` silently plays the newest one.
- **Keep the 0 → 1 s `media_seek` rewrite**: MA 2.9.9 reads a 0 seek as none.

## Watches (ADR 0038)

- Only an `assistant_watch_<id>` automation with parsable metadata is a watch; the alarm bridge and blueprints stay untouchable. A failed listing fails retryably, never empty.
- **The automation's contract with the callback**: every prompt callback is `continue_on_error`; a `once` watch's `turn_off` is guarded on the callback's status `< 400` (a `rest_command` does not abort on an error status).
- **A fire asks the prompt as the watch keeps it**; what HA posted is only the report.
- **Spent** = off, fired, and last written armed: a refused fire stamps `last_triggered` on a watch that stays on.
- A watch on a person's glucose is Sugary's where Sugary serves `glucose-watches`; the two skill descriptions divide by subject.
