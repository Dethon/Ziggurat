---
paths:
  - "Accounts/**"
  - "Tests/Integration/Accounts/**"
  - "Tests/Integration/Fixtures/AccountsServer.cs"
---

# The accounts service

**Not an MCP server**: Domain is its one project reference, no Infrastructure.

## The store

- **Nothing in the model or migrations names SQLite**: opaque string keys (never generated integers), UTC instants, string enums, no raw SQL or JSON columns.
- **A new migration must be stripped of provider store types** (every `type: "TEXT", ` and `.HasColumnType(...)`); `has-pending-model-changes` must stay clean (`MigrationsMatchTheModelTests`).
- `LinkedIdentity.Identity`/`BoundChat.ChatId` are spelled as the channel spells them; the channel server must match.
- **Link tokens and session cookies are stored only as SHA-256 hashes.**

## Links

- **A person's newest recovery link closes their earlier ones** (user's decision, 2026-11-05).
- A token is also Telegram's start parameter: it must stay within 64 of `[A-Za-z0-9_-]`.
- **One transaction each**: a redemption spends its link and creates the person; a passkey revoke takes its sessions; a disable revokes every session.
- **Spent only at the ceremony's finish**, by a conditional update inside the passkey's transaction, so racing ceremonies cannot both write. A Telegram already held is refused **before** anything is spent.

## Sessions and pages

- `ziggurat_session` is Secure always (localhost counts as secure; no development exception).
- Ending a session (revoke, disable, sign-out) announces `SessionsEnded`; a role or sees-all change `PeopleChanged`: the hub depends on both.
- A person's **last passkey cannot be revoked from their own page**: only an owner's recovery link would let them back in.
- **No recovery link is ever minted for the operator** except by the container command: an owner who could would take the dashboard.
- Every page carries a `returnUrl` (installed apps have no Back), followed only onto `ReturnUrls.Allowed`.
- An avatar path must start with exactly one `/`, no `\`: a browser reads `//host` or `/\host` as another site.
- The account page prints `scripts/enroll-voice.sh`: rename both (`AccountPageTests`).
- `/accounts/*` is unchecked by the proxy (but `/accounts/admin/*`): `PageGuard` reads the cookie itself.
- The antiforgery cookie is **not** Secure: TLS ends at the proxy and antiforgery throws on plain HTTP.

## Disabled members

**Nothing is deleted or spent**: every store vouching for a person refuses a disabled one itself; re-enabling clears `User.DisabledAt`.

- Sign-in says "disabled" only after the signature verified.
- **What an owner handed out** (invite, group code, another's recovery link) opens only while its minter is still an enabled owner or the operator (user's decision, 2026-11-05).
- The agent's side: `person-assertions.md`, "Disabled members".

## The session check

- **Always all four `X-Ziggurat-*` headers** (`ForwardedAccount.Headers`, conformance-checked). `channel` is required, so no block hands out an assertion naming nothing.
- **Never add a site-level strip of `X-Ziggurat-*`**: Caddy runs it after `forward_auth` and blanks what `copy_headers` set.
- **WebChat is a member's only once an owner turns it on** (user's decisions, 2026-12-04): off for newcomers, on for those present at migration, always on for owners and the operator. Off, the chat's channels (`signalr`, `persons-apps`, `sexytime`) answer 403 `no-webchat`; others let them in.
- A suspended household is checked first: 403, session kept.
- **An installed app's own files are served signed out** (`@shell`): a service worker is replaced by fetching its files signed in or not, so checked files would strand an old app. Pages and `/api` stay checked.

## The app sign-in

- **The apps domain is not `AllowedOrigins`** (Fido2's origins); `APPSDOMAIN` is held equal across accounts, proxy and apps server.
- A code is **taken on its first redemption, whatever origin it names**.

## Ceremonies

- Pages send a strict CSP and `no-referrer`: the enrollment address carries its token.
- `/accounts/theme.js` reads the chat client's `localStorage` key `theme` (`WebChat.Client/wwwroot/js/page.js`): rename both or neither.
- `/accounts/signed-out.js` (the sign-in page) deletes the chat client's IndexedDB database `webchat-last-visit` (`WebChat.Client/wwwroot/js/last-visit.js`): rename both or neither.
- **Sign-in auto-offers the passkey only in an installed app, at most once a minute**, never after `signedOut=1` — deliberate.
- Tests: CDP's virtual authenticator belongs to the page, so sign in after enrollment on the same page.

## Commands

- Verbs: `AccountsCommand`. **Scripts read their output: keep it stable.** A tunnel credential is printed last, alone on its line, never again.
- Retire signing keys only after the assertion lifetime plus 30 s skew (`service-identity.md`, "Keys").
- An empty `Telegram:BotUsername` is safe; a wrong one hands every code to that bot's owner.
- Time is `AccountsClock`, never the container's `TimeProvider` (tests move it without moving Kestrel).
