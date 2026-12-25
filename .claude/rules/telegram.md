---
paths:
  - "McpChannelTelegram/**"
---

# Telegram channel

- **A message is admitted only when `From.Id` is linked to an account**, never by username or name (changeable, reassignable). In a group the person must also belong to the bound household. An accounts outage or a WebChat-off answer is never cached.
- **`LinkCache:Linked` stays at most half an assertion's lifetime**: a turn carries the cached answer's assertion.
- The ways in (`/start <code>`, `/web`, `/bind <code>`) are answered before any lookup and are never turns. `/web` sends no link in a group: whoever opens it gets into the account.
- In a group only a command or a forum thread is addressed to the bot, and a notify-mode `request_approval` is posted nowhere (user's decisions, 2026-11-06).
- **One shared bot plus every household's bots.** A household's bot admits only its household and never writes first for another. A person's private chat id is the same on every bot, so two bots share one conversation; a reply goes through the bot the chat last wrote through.
- `Principal` `Sender`/`UserId` stay the username: the approval router is keyed by it. Who may answer comes from the call token, never the emitted sender.
- Callback data is 64 bytes: ids and a choice's place, never its text.
- **Words from a question's asker are its answer, never a turn** (`QuestionRouter`): in a private chat or forum thread, or as a reply to the question's message. In a group a plain message answers only as such a reply; a command or a message carrying a file never does.
