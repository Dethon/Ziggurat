---
paths:
  - "Accounts/Admin/AgentHolders.cs"
  - "Accounts/Admin/AgentVersions.cs"
  - "Accounts/Admin/HouseholdAgentsAdmin.cs"
  - "Accounts/Admin/HouseholdMembersAdmin.cs"
  - "Accounts/Admin/HouseholdFeaturesAdmin.cs"
  - "Accounts/Admin/HouseholdSpacesAdmin.cs"
  - "Accounts/Admin/HouseholdAppLimitsAdmin.cs"
  - "Accounts/Admin/HouseholdServersAdmin.cs"
  - "Accounts/Admin/HouseholdSchedules.cs"
  - "Accounts/Admin/HouseholdUsage*.cs"
  - "Accounts/Members/MemberStore.cs"
  - "Accounts/Tunnels/TunnelCredentialStore.cs"
  - "Domain/DTOs/Admin/**"
  - "WebChat.Client/Pages/Admin/**"
  - "WebChat.Client/State/Admin/**"
  - "WebChat.Client/Components/Admin/**"
  - "Tests/E2E/WebChat/Household*E2ETests.cs"
---

# The owners' admin pages

Routes and merging: `admin.md`. **A recorded summary names ids and changed fields, never a name, instructions, link, credential or value.** A minted link, code or credential is shown once.

## Agents

- **Only the name and custom instructions are the owner's**; the `definition` is shown read only, never a bot token (user's decision, 2026-11-13).
- **Removing is refused, never cascaded** (user's decision, 2026-11-05): `AgentHolders` lists what holds an agent, and anything new that keeps an agent's id joins it. One that could not be asked holds it too. Built apps alone do not (user's decision, 2026-12-27): the page names them, and says its conversations are hidden.
- **A removed agent's id is never reused**: it keys conversations, schedules and a bound bot.
- Versions are a table, not the section, which goes to the agent on every turn.

## Members

- An owner's WebChat stays on. The last enabled owner is neither demoted nor disabled, checked inside the one `UPDATE`.
- **The operator** is never disabled or sent a recovery link by an owner: a link would hand over the dashboard.

## Spaces

- **The default space is never removed** (removed spaces' topics are listed there, alarms push there); a slug is never edited, nor an app space's app.
- **An app space's approved reach is only what the page sent**, never stamped from the listing, or a publish between load and save is approved unseen. Its name and colour come from the app.
- An unreachable apps listing refuses only a new app space or a changed approval.
- A features save strips the `apps` feature and keeps it as stored.

## Apps

- Caps and storage limits are checked only when a save changes them, so a deleted app's blocks no other save.
- An app's own storage limit is set for a published app alone (user's decision, 2026-12-16).

## Own servers

- The relay not answering is `Unknown`, never `Offline`.
- **A revoke matches the household and the id together**: an id is no secret.

## Usage

- The figures are the Observability host's; unreachable is 503, never a month with nothing used. The credential is an assertion this service signs on `AppChannels.Usage`; the admin assertion is never passed on.
