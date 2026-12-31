---
paths:
  - "Accounts/Mailboxes/**"
  - "Accounts/OAuth/**"
  - "Accounts/Pages/MailboxPages.cs"
  - "Accounts/Internal/MailboxesApi.cs"
  - "Domain/DTOs/Mail/**"
  - "Tests/Integration/Fixtures/FakeOutlook.cs"
---

# Linked mailboxes

- **A mailbox is its person's alone** (user's decision, 2026-12-31): any member links their own with no owner's switch, and no owner, operator page or grant opens another's.
- **The refresh token never leaves accounts**; `mcp-mail` alone is lent an access token. It names the person instead of proving them, unlike a household's configuration, because it also reads mailboxes on a clock.
- A disabled member's or suspended household's mailbox is listed as `Stopped`, never left out: the mail server deletes what it kept of a mailbox it is no longer told of.
- **The callback's address is registered with Microsoft** (README, "Outlook mailboxes"): moving the route breaks every deployment's app.
- A sign-in is sealed for household + person + mailbox, under the household's data key: `rewrap-household-keys` opens each one too.

## Microsoft, as seen on 2026-12-31 with a personal account

- It consents to an app nobody verified, and answers no lifetime for the refresh token. A replaced one still refreshes.
- There is no address to end a sign-in at: only the person removes the app, on their Microsoft account.
- An ended sign-in is `invalid_grant`; a wrong or expired app secret is `invalid_client`, which linking again does not mend.
