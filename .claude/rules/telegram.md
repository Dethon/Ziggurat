---
paths:
  - "McpChannelTelegram/**"
---

# Telegram channel

- **A message is admitted only when `From.Id` is linked to an account** (`TelegramGate` → `TelegramAccess`), never by username, chat name or first name (changeable, reassignable). In a group the person must also belong to the group's bound household. An accounts outage is never cached (not a stranger); neither is a WebChat-off answer.
- **`LinkCache:Linked` stays at most half an assertion's lifetime**: a turn carries the cached answer's assertion (`DeploymentConformanceTests`).
- The ways in (`/start <code>`, `/web`, `/bind <code>`) are answered before any lookup and are never turns. `/web` sends no link in a group: whoever opens it gets into the account.
- In a private chat everything is addressed to the bot; in a group only a command or a forum thread (user's decision, 2026-11-06). A notify-mode `request_approval` is posted nowhere (user's decision, 2026-11-06).
- **One shared bot plus every household's bots**, re-read from the accounts service every `Bots:Refresh`; an outage leaves them polling. A household's bot admits only its household and never writes first for another (`BotsPreferring`). A bot's key (`shared`, `{householdId}.{agentId}`) is what attachment references name.
- A person's private chat id is their Telegram id on every bot, so two bots share one conversation; a reply goes through the bot the chat last wrote through.
- `Principal` `Sender`/`UserId` stay the username (the id when none): the approval router is keyed by it. Who may answer an approval comes from the call token (`CallTurn`), never the emitted sender; anyone else's tap leaves it pending.
- An approval id is a whole GUID: `tool_always:<id>` is 44 of Telegram's 64 callback bytes.
