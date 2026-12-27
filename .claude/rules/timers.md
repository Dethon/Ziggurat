---
paths:
  - "McpServerTimers/**"
  - "Domain/Tools/Timers/**"
  - "Domain/Prompts/TimerPrompt.cs"
  - "Domain/Prompts/Skills/countdown-timers.md"
  - "Domain/Contracts/*Alert*.cs"
  - "Domain/Contracts/IInsistentAnnouncer.cs"
  - "Domain/Contracts/ISatelliteCatalog.cs"
  - "Domain/Contracts/IHouseholdVoices.cs"
  - "Domain/Alerts/**"
  - "Domain/Monitor/AlertRelay.cs"
  - "Infrastructure/Clients/Voice/**"
  - "Infrastructure/Timers/**"
  - "McpChannelSignalR/Services/AlertService.cs"
  - "McpChannelTelegram/McpTools/*Alert*"
---

# Timers

- **A timer is its household's, from the verified call** (`TimerFileSystem.For(caller)`); a call for nobody is refused.
- **`timers_prompt` is cached once for all households**: a roster of satellites there leaks across them.
- **Where an alert rings** (`Domain/Alerts/AlertRinger.cs`, timers and Sugary's alarms alike): a `target` on the household's satellites, else its people's channels. The channels also ring whenever no satellite is known to: all offline, voice server unreachable or failing, target gone since (user's decisions, 2026-11-06 and 2026-12-27).
- **An alert's tone never waits for its words.** With none after 10 s it rings on the channels too, saying what it is about. One id covers both places: `AnnounceRequest.AlertIds` tells the voice server, `settle_alert` stops the satellites, and the voice server's alert stop settles the channels (user's decision, 2026-12-27).
- **Only the voice hub resolves targets**, so create-time validation matches fire-time routing; unreachable at create arms nothing. Keep the voice contracts household-free: `IHouseholdVoices.For` binds them.
- Reached only through the agent's relay (`tunnel-forwarding.md`).
- **Channel alerts**: one no agent took is logged as not rung, never rung late; only the owner's dismissal counts.
