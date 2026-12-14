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
- **Words from a question's asker are its answer, never a turn** (`QuestionRouter`, `ask_question`): typed or dictated, in a private chat or forum thread (the oldest of theirs waiting there), or as a reply to the question's message anywhere. In a group a plain message answers only as such a reply; a command or a message carrying a file is never an answer. Who may answer is the approval's rule (`Answerers`), by tap and by text alike; anyone else's text is the message it would be without a question. A question is its asking bot's: words to another bot of the same chat answer nothing.
- A choice's callback is `ask:<question id>:<place>` (38 bytes): its place among the choices, never its text. A question waits `Questions:Timeout`, not an approval's two minutes.
- A text that only repeats the question its turn then asks is not sent: the question's own message says it (`SendReplyTool`).
- `send_file` sends and keeps nothing (ADR 0022): a PNG, JPEG or WebP of at most 10 MB as a photo, anything else — and a photo Telegram refuses — as a document under its own name.
