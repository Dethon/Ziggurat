---
paths:
  - "Accounts/Admin/HouseholdAgentsAdmin.cs"
  - "Accounts/Admin/AgentVersions.cs"
  - "Accounts/Admin/HouseholdSchedules.cs"
  - "Accounts/Admin/HouseholdMembersAdmin.cs"
  - "Accounts/Admin/HouseholdFeaturesAdmin.cs"
  - "Accounts/Admin/HouseholdSpacesAdmin.cs"
  - "Accounts/Admin/HouseholdAppLimitsAdmin.cs"
  - "Domain/DTOs/Admin/AdminAppLimits.cs"
  - "WebChat.Client/Pages/Admin/HouseholdAppsPage.razor"
  - "WebChat.Client/State/Admin/HouseholdAppAsksStore.cs"
  - "WebChat.Client/State/Admin/AppLimitDrafts.cs"
  - "WebChat.Client/State/Effects/HouseholdAppAsksEffect.cs"
  - "WebChat.Client/State/Admin/HouseholdAppStorageStore.cs"
  - "WebChat.Client/State/Effects/HouseholdAppStorageEffect.cs"
  - "Tests/Integration/Accounts/HouseholdAppLimitsAdminTests.cs"
  - "Tests/E2E/WebChat/HouseholdAppsE2ETests.cs"
  - "Accounts/Admin/HouseholdServersAdmin.cs"
  - "Accounts/Admin/HouseholdUsageAdmin.cs"
  - "Accounts/Admin/HouseholdUsageClient.cs"
  - "Accounts/Admin/HouseholdAppsClient.cs"
  - "WebChat.Client/Components/Admin/AppSharedFacts.razor"
  - "Accounts/Members/MemberStore.cs"
  - "Accounts/Tunnels/TunnelCredentialStore.cs"
  - "Accounts/Tunnels/ConnectedServersClient.cs"
  - "Domain/DTOs/Admin/AdminAgents.cs"
  - "Domain/DTOs/Admin/AdminMembers.cs"
  - "Domain/DTOs/Admin/AdminSpaces.cs"
  - "Domain/DTOs/Admin/AdminServers.cs"
  - "Domain/DTOs/Admin/AdminUsage.cs"
  - "Domain/DTOs/Household/SpaceListing.cs"
  - "WebChat.Client/Pages/Admin/HouseholdAgentsPage.razor"
  - "WebChat.Client/Pages/Admin/HouseholdMembersPage.razor"
  - "WebChat.Client/Pages/Admin/HouseholdFeaturesPage.razor"
  - "WebChat.Client/Pages/Admin/HouseholdSpacesPage.razor"
  - "WebChat.Client/Pages/Admin/HouseholdServersPage.razor"
  - "WebChat.Client/Pages/Admin/HouseholdUsagePage.razor"
  - "WebChat.Client/State/Admin/HouseholdAgentsStore.cs"
  - "WebChat.Client/State/Admin/HouseholdMembersStore.cs"
  - "WebChat.Client/State/Admin/HouseholdFeaturesStore.cs"
  - "WebChat.Client/State/Admin/HouseholdSpacesStore.cs"
  - "WebChat.Client/State/Admin/HouseholdServersStore.cs"
  - "WebChat.Client/State/Admin/HouseholdUsageStore.cs"
  - "WebChat.Client/State/Admin/SpaceDrafts.cs"
  - "WebChat.Client/State/Effects/HouseholdAgentsEffect.cs"
  - "WebChat.Client/State/Effects/HouseholdMembersEffect.cs"
  - "WebChat.Client/State/Effects/HouseholdFeaturesEffect.cs"
  - "WebChat.Client/State/Effects/HouseholdSpacesEffect.cs"
  - "WebChat.Client/State/Effects/HouseholdServersEffect.cs"
  - "WebChat.Client/State/Effects/HouseholdUsageEffect.cs"
  - "WebChat.Client/Components/Admin/AgentDefinitionText.cs"
  - "WebChat.Client/Components/Admin/MemberDrafts.cs"
  - "WebChat.Client/Components/Admin/FeatureHints.cs"
  - "WebChat.Client/Components/Admin/ServerCredentialPlace.cs"
  - "WebChat.Client/Components/Admin/UsageTable.razor"
  - "Tests/Integration/Accounts/HouseholdAgentsAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdMembersAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdFeaturesAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdSpacesAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdServersAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdUsageAdminTests.cs"
  - "Tests/E2E/WebChat/HouseholdAdminE2ETests.cs"
  - "Tests/E2E/WebChat/HouseholdMembersE2ETests.cs"
  - "Tests/E2E/WebChat/HouseholdSpacesE2ETests.cs"
  - "Tests/E2E/WebChat/HouseholdServersE2ETests.cs"
  - "Tests/E2E/WebChat/HouseholdUsageE2ETests.cs"
---

# The owners' admin pages

Routes and merging: `admin.md`. **A recorded summary names ids and changed fields, never a name, instructions, link, credential or value.** A minted link, group code or credential is shown once, in its answer; only its hash is kept.

## Agents

- **The `definition` is shown read only, never a bot token** (user, 2026-11-13). **Only the name and custom instructions are the owner's**; nothing else in an edit binds. Their limits are the admin API's alone: the operator's `set-household-config` is not held to them.
- **Removing is refused, never cascaded**, for the default or last agent, one a space opens on, one running schedules (unreadable Redis is 503), and one a Telegram bot answers as (user's decision, 2026-11-05).
- **A removed agent's id is never reused**: it keys conversations, schedules and a bound bot.
- Its conversations are hidden, and the page says so rather than refusing (user's decision, 2026-11-05).
- **Versions are a table, not the section**: the section goes to the agent on every turn and the operator's command rewrites it whole.

## Members

- **An owner's WebChat stays on**; a promotion turns it on.
- **The last enabled owner** is neither demoted nor disabled, checked inside the one `UPDATE`.
- **The operator** is never disabled or sent a recovery link by an owner (403): a link would hand an owner the dashboard.

## Spaces and features

- **The `apps` feature is read only to owners**: a features save strips it and keeps it as stored (`admin-operator.md`).
- **The default space is never removed**: removed spaces' topics are listed there and alarms push there.
- **A slug is never edited, and what a space is never changes under it** (an app space's app is fixed).
- An app space's name and colour are stamped from the app on every save, never the page's word.
- **Its approved reach is only ever what the page sent**, never stamped from the listing, so a publish between load and save is never approved unseen. What the approval grants: `apps.md`, "App spaces".
- An unreachable apps listing refuses only a new app space or a changed approval (503).

## Apps

- Caps and storage limits are checked only when a save sets or changes them, so a deleted app's limit blocks no other save. Bounds are the section's rules, so the operator is held to them too. Counting: `apps.md`, "The daily cap"; storage: `apps.md`, "Storage".
- **An app's own storage limit is set for a published app alone** (user's decision, 2026-12-16), so an app at its limit mid-build is published before an owner raises it.

## Own servers

- **The relay not answering is `Unknown`, never `Offline`.**
- `lemonade` is minted here but is never a tool server; an outpost is one by its verified name, not by who minted it.
- **A revoke matches the household and the id together**: an id is no secret.

## Usage

- **The figures are the Observability host's**; unreachable is 503, never a month with nothing used.
- **The credential is an assertion this service signs** on `AppChannels.Usage`, a channel no proxy block names; the admin assertion is never passed on, and the route reads no `?household=`.

## E2E tests

Agents, members and apps tests work in the stack's second household (an added agent makes every page refetch; the home's turns read its caps). Spaces and servers tests use their own tagged item in the home and never save features.
