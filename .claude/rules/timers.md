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
  - "Domain/Monitor/AlertRelay.cs"
  - "Infrastructure/Clients/Voice/**"
  - "Infrastructure/Timers/**"
  - "McpChannelSignalR/Services/AlertService.cs"
  - "McpChannelTelegram/McpTools/*Alert*"
---

# Timers

- **A timer is its household's, from the verified call** (`TimerFileSystem.For(caller)`); a call for nobody is refused.
- **`timers_prompt` is cached once for all households**: a roster of satellites there leaks across them.
- **Where it rings**: a `target` on the household's satellites, else the owner's channels. An all-offline target or a voice server unreachable at the due second also rings on channels (user's decision, 2026-11-06).
- **Only the voice hub resolves targets**, so create-time validation matches fire-time routing; unreachable at create arms nothing. Keep the voice contracts household-free: `IHouseholdVoices.For` binds them.
- Reached only through the agent's relay (`tunnel-forwarding.md`).
- **Channel alerts**: one no agent took is logged as not rung, never rung late; only the owner's dismissal counts.
