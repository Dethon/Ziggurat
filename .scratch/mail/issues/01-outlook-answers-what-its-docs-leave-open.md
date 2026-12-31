# Outlook answers what its docs leave open

Status: ready-for-human
Blocked by: none

## What

The app is registered with Microsoft and a new test account answers what the documentation does not say, before anything
is built on it. Only the user can do the registration: it asks for an Azure account and a tenant.

- The app serves personal accounts, with a redirect to the accounts service and one to localhost for this probe.
- Its delegated permissions are the spec's table plus the ones that keep a sign-in alive and name the account.
- Its secret goes into a local file or `.env`, never into the chat, a commit or this ticket.
- The test account is new. The user's own mailbox is not touched.

The probe script stays beside the spec, reading its credentials from outside the repository.

## By hand, once

Labels as Microsoft Learn gives them on 2026-12-31. An app needs a tenant even to serve personal accounts alone, and a tenant
comes with an Azure account, whose free sign-up asks for a payment card.

1. A **new** Outlook.com account at `https://signup.live.com`, for the probe alone.
2. At `https://entra.microsoft.com`, with the Azure account: **Entra ID** > **App registrations** > **New registration**. Under
   **Supported account types** choose **Personal accounts only**, then **Register**.
3. **Authentication** > **Add Redirect URI** > **Web**: `http://localhost:8400/callback`. The accounts service's own address is
   added with ticket 04.
4. **API permissions** > **Add a permission** > **Microsoft Graph** > **Delegated permissions**: `Mail.ReadWrite`, `Mail.Send`,
   `MailboxSettings.ReadWrite`, `Contacts.ReadWrite`, `offline_access`, `openid`, `profile`, `email`.
5. **Certificates & secrets** > **Client secrets** > **New client secret**. It lasts 24 months at most, and its **Value** is
   shown once.
6. The **Application (client) ID** from **Overview** and that value go into `~/.config/ziggurat-mail-probe/app.json`, as
   `{"client_id": "...", "client_secret": "..."}`.
7. `python3 .scratch/mail/probe/outlook_probe.py login`, signing in as the test account. After it `run` answers what is below,
   and `clean` removes what it left.

## Done when

- [x] A personal account can sign in and consent to the app, unverified as it is. If it cannot, stop: the spec needs
      another way in.
- [x] Recorded: what a sign-in answers about its lifetime, and that a refresh replaces the refresh token.
- [x] Recorded: whether folder and message delta answer immutable ids, and that an id survives a move.
- [x] Recorded: how long 2,000 moves take in batches of 20, four at a time, and what throttling answers inside a batch.
- [x] Recorded: whether a search can be held to one folder, and in what order it answers.
- [x] Recorded: a rule made, changed, turned off and removed; which conditions and actions a personal account refuses.
- [x] Recorded: where a removed contact goes; whether a draft made here can be opened and finished in Outlook; the
      largest attachment it takes.
- [x] The answers are under `## Answer` here, and every spec decision they contradict is corrected.

## Answer

Asked of a new personal account on 2026-12-31, its mailbox empty but for what the probe made.

- **Sign-in.** A personal account consents to the unverified app. The access token lives 3,599 s; nothing says how long the
  refresh token does. A refresh answers another refresh token, and the one replaced still refreshes. A refresh token that is
  no good is `invalid_grant` (400), a wrong app secret `invalid_client` (401).
- **Ids.** Folder and message delta answer the immutable id, and a message keeps it through a move.
- **First copy.** 2,002 messages with their previews came by delta in 8 s, newest first. A page holds 512 at most, asked for
  1,000. One request answers every folder at any depth, each of the mailbox's own naming what it is (`wellKnownName`).
- **Changes.** A changed message comes back as its id and what changed alone (`id`, `isRead`, `parentFolderId`), a new one
  whole, one that left as `@removed`. A cursor that is no good answered 400.
- **Size.** Delta refuses to be asked a message's size (400), though a plain listing answers it.
- **Moves.** 2,000 took 223 s in batches of 20, four at a time, with 7,063 answers of 429 inside the batches: Outlook runs a
  batch's requests side by side and takes about four at once. With each request waiting for the one before it (`dependsOn`)
  the same took 65 s, with 15 to do again after one wait of 5 s. Those after a throttled one answer 424 and were not run. 300
  moves: 35 a second so, against 15 in batches of 4, 18 one by one four at a time, and 11 in one batch of 20 in turn.
- **Search.** `$search` is held to the folder asked and answers newest first, by date received. `$orderby` or `$filter`
  beside it is refused (400).
- **Rules.** Made, changed, turned off and removed. The 18 conditions tried, the six actions and an exception are all taken and read
  back as written.
- **Contacts.** A removed one goes to Deleted Items and still opens by its id, but is among no contacts. A change of its folder
  answers 200 and is not made, and no move takes it: undo makes it again.
- **Drafts.** An attachment of up to 36 MB is taken, through an upload session. One of 40 or 48 MB is refused with a 400 at the
  part that would pass 37.5 MB, never when the session is opened, so the limit is checked here before anything is sent. A
  503 part way passes: 36 MB met one, and went through minutes later.

**Still for a person to look at**, in Outlook on the web: whether the draft `ziggurat-probe draft` can be changed and sent there
(ticket 11), and whether a removed contact stands under People > Deleted and `Restore` works (ticket 14). Nothing before those waits for it.
