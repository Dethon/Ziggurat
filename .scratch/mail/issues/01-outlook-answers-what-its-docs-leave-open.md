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

The probe was run against a stand-in Graph only: what the real one answers differently is its first finding.

## Done when

- [ ] A personal account can sign in and consent to the app, unverified as it is. If it cannot, stop: the spec needs
      another way in.
- [ ] Recorded: what a sign-in answers about its lifetime, and that a refresh replaces the refresh token.
- [ ] Recorded: whether folder and message delta answer immutable ids, and that an id survives a move.
- [ ] Recorded: how long 2,000 moves take in batches of 20, four at a time, and what throttling answers inside a batch.
- [ ] Recorded: whether a search can be held to one folder, and in what order it answers.
- [ ] Recorded: a rule made, changed, turned off and removed; which conditions and actions a personal account refuses.
- [ ] Recorded: where a removed contact goes; whether a draft made here can be opened and finished in Outlook; the
      largest attachment it takes.
- [ ] The answers are under `## Answer` here, and every spec decision they contradict is corrected.
