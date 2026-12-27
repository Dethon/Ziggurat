---
paths:
  - "Accounts/**"
  - "Tests/Integration/Accounts/**"
  - "DockerCompose/caddy/Caddyfile"
---

# The accounts service

Not an MCP server: Domain is its one project reference.

- **Nothing in the model or migrations names SQLite**: opaque string keys, UTC instants, string enums, no raw SQL or JSON columns. Strip a new migration of provider store types (`type: "TEXT", `, `.HasColumnType(...)`).
- `LinkedIdentity.Identity`/`BoundChat.ChatId` are spelled as the channel server spells them.
- Link tokens and session cookies are stored as SHA-256 alone. A token is also Telegram's start parameter: at most 64 of `[A-Za-z0-9_-]`.
- A link is spent only at the ceremony's finish, in the passkey's own transaction, and judged again by the statement that spends it; a Telegram already held is refused before anything is spent.
- An invite to a suspended household waits until it is resumed; a recovery link there opens (user's decision, 2026-12-27).
- A person's newest recovery link closes their earlier ones; what an owner handed out opens only while its minter is still an enabled owner or the operator (user's decisions, 2026-11-05).
- **No recovery link is minted for the operator** but by the container command: an owner who could would take the dashboard. Nor does another owner change their role (user's decision, 2026-12-27). Nobody revokes their own last passkey.
- Ending a session announces `SessionsEnded`; a role or sees-all change, `PeopleChanged`: the hub depends on both.
- **Disabled: nothing is deleted or spent**; every store vouching for a person refuses a disabled one itself, and sign-in says "disabled" only once the signature verified. The agent's side: `person-assertions.md`.
- Rename on both sides or neither: the account page and `scripts/enroll-voice.sh`; `/accounts/theme.js` and the chat client's `localStorage` key `theme`; `/accounts/signed-out.js` and its IndexedDB `webchat-last-visit`.
- Every page carries a `returnUrl` (installed apps have no Back).
- The session cookie is always Secure; the antiforgery cookie is not (TLS ends at the proxy, and antiforgery throws on plain HTTP).
- Sign-in auto-offers the passkey only in an installed app, once a minute at most, never after `signedOut=1`: deliberate.
- Scripts read the commands' output: keep it stable.
- Time is `AccountsClock`, never the container's `TimeProvider` (tests move it without moving Kestrel).
- Tests: CDP's virtual authenticator belongs to the page, so sign in after enrollment on the same page.

## The session check

- Always all four `X-Ziggurat-*` headers. **Never add a site-level strip of them**: Caddy runs it after `forward_auth` and blanks what `copy_headers` set.
- `/accounts/*` is unchecked by the proxy, but for `/accounts/admin/*`: `PageGuard` reads the cookie itself.
- **WebChat is a member's only once an owner turns it on** (user's decision, 2026-12-04), always on for owners and the operator. Off, the chat's channels answer 403 `no-webchat`; the others let them in.
- An installed app's own files are served signed out (`@shell`), or an old app could never update its worker.
- The apps domain is never in `AllowedOrigins` (Fido2's origins).
