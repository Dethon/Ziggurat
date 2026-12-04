---
paths:
  - "McpServerTimers/**"
  - "Domain/Tools/Timers/**"
  - "Domain/Prompts/TimerPrompt.cs"
  - "Domain/Prompts/Sections/timers_prompt.md"
  - "Domain/Prompts/CountdownTimersSkill.cs"
  - "Domain/Prompts/Skills/countdown-timers.md"
  - "Domain/Contracts/IInsistentAnnouncer.cs"
  - "Domain/Contracts/IAlertDismisser.cs"
  - "Domain/Contracts/ISatelliteCatalog.cs"
  - "Domain/Contracts/IHouseholdVoices.cs"
  - "Domain/Contracts/IChannelAlerts.cs"
  - "Domain/Contracts/IAlertChannel.cs"
  - "Domain/Contracts/ITimerStore.cs"
  - "Domain/DTOs/Voice/ArmedTimer.cs"
  - "Domain/DTOs/Channel/ChannelAlert.cs"
  - "Domain/Monitor/AlertRelay.cs"
  - "Infrastructure/Clients/Voice/**"
  - "Infrastructure/Timers/**"
  - "McpChannelVoice/Services/VoiceHubAuth.cs"
  - "McpChannelSignalR/Services/AlertService.cs"
  - "McpChannelTelegram/McpTools/*Alert*"
---

# Timers

- **A timer is its household's, from the verified call**: everything goes through `TimerFileSystem.For(caller)`; a call for nobody (the bare instance too) is refused, so tests arm through `For` (`EvalStack.ArmAsync`).
- **`timers_prompt` is cached once for all households**: keep it `TimerPrompt.Build([])`; satellites are read per call (a roster there leaks across households). Doing rules live in the `countdown-timers` skill.
- **Where it rings**: a `target` on the household's satellites, else the owner's channels (the guest has none: refused). An all-offline target or a voice server unreachable at the due second also rings on channels (user's decision, 2026-11-06).
- **Only the voice hub resolves targets**, so create-time validation matches fire-time routing; unreachable at create arms nothing. Keep the three voice contracts household-free (voice and HA implement them); `IHouseholdVoices.For` binds them.
- **Reached only through the agent's relay** (`.claude/rules/tunnel-forwarding.md`); `VoiceHubAuth.BindToLoopbackOnly` stays false.
- **Channel alerts** (flow: `AlertRelay`'s header): one no agent took is logged as not rung, never rung late. The owner named is the timers server's word from the arming call; only the owner's dismissal counts.
