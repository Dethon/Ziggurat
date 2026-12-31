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
