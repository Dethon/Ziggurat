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
  - "Mcp.Hosting/ChannelAlerts.cs"
  - "Infrastructure/Clients/Voice/**"
  - "Infrastructure/Timers/**"
  - "McpChannelSignalR/Services/AlertService.cs"
  - "McpChannelTelegram/McpTools/*Alert*"
---

# Timers

- **A timer is its household's, from the verified call** (`TimerFileSystem.For(caller)`); a call for nobody is refused.
- **`timers_prompt` is cached once for all households**: a roster of satellites there leaks across them.
- **Where an alert rings** (`Domain/Alerts/AlertRinger.cs`, timers and Sugary's alarms alike): a `target` on the household's satellites, else its people's channels. The channels also ring whenever no satellite is known to: all offline, voice server unreachable or failing, target gone since (user's decisions, 2026-11-06 and 2026-12-27).
- **An alert's tone never waits for its words.** With none after 10 s it rings on the channels too, saying what it is about. One id covers every place and person: `AnnounceRequest.AlertId` tells the voice server, `settle_alert` stops the satellites, and the voice server's alert stop settles the channels (user's decision, 2026-12-27).
- **How long an alert rings is `RingPlan`'s alone**, for the satellites, the channels and their notifications (`AlertReminders`): an alarm rings until stopped, half an hour at most; a count somebody wrote stands (user's decision, 2026-12-27).
- **Unanswered for three minutes** (`Alert.UnansweredAfter`), the voice server posts its webhook, once, and the agent's relay takes a glucose alarm to its people's channels (`ChannelsFrom`): it alone hears both the satellites' stop and who the people are. The raiser hands it over at the start.
- **Only the voice hub resolves targets**, so create-time validation matches fire-time routing; unreachable at create arms nothing. Keep the voice contracts household-free: `IHouseholdVoices.For` binds them.
- Reached only through the agent's relay (`tunnel-forwarding.md`).
- **Channel alerts**: one no agent took is logged as not rung, never rung late, unless it rings at the satellites meanwhile; only its people's dismissal there counts, any one's for all of them. An agent that arrives (`ChannelInbox.PollerArrived`) is handed all that still rings, so one alert may come in several copies: it carries moments, never lengths of time.
- **`./dismiss` asks the agent** (`/internal/alerts/dismiss`, on the timers server's credential), since the relay alone knows what every server raised. `AlertDismissal.MayStop`: a timer is anyone's at home to stop, guests included; a glucose alarm on somebody's channels is its people's alone, and nobody else is told it rings. On satellites anyone stops anything.
- **`no_answer` from `offer_alert` is never, an error is not now**: the relay (`AlertRelay`) alone tries again, an offer and a settle alike, until the alert could ring no longer.
