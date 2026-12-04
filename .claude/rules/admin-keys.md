---
paths:
  - "Accounts/Admin/KeysAdmin.cs"
  - "Accounts/Keys/**"
  - "Domain/DTOs/Admin/AdminProtocol.cs"
  - "WebChat.Client/Pages/Admin/HouseholdKeysPage.razor"
  - "WebChat.Client/State/Admin/HouseholdKeysStore.cs"
  - "WebChat.Client/State/Effects/HouseholdKeysEffect.cs"
  - "WebChat.Client/Components/Admin/CheckAgainButton.razor"
  - "WebChat.Client/Components/Admin/KeyStatusView.razor"
  - "Infrastructure/Agents/ChatClients/RefusedKeyReportingChatClient.cs"
  - "Infrastructure/Agents/ChatClients/IHouseholdKeyReports.cs"
  - "Tests/Integration/Accounts/KeysAdminTests.cs"
  - "Tests/Integration/Fixtures/FakeKeyProviders.cs"
  - "Tests/E2E/WebChat/HouseholdKeysE2ETests.cs"
---

# The admin API: keys and probes

- **A key is saved only after its provider was asked** (`Accounts/Keys/KeyProbes.cs`): rejected refuses the save; unreachable saves with a warning. Only the probe's listed refusals reject — **5xx, 429, a timeout is unreachable**, never a refusal.
- **Brave has no free key-check route**: every save or check spends one query, and its 422 is read by body (`SUBSCRIPTION_TOKEN_INVALID`) — another 422 is unreachable.
- The probes' `key-probes` client has its request loggers removed, and a Telegram token is shape-checked before it enters the URL path: the token is in the URL.
- One bot is never bound to two agents (`KeySlot.TelegramBot` moves it).
- A non-home household's Lemonade box must be a public https address; one **through the tenant kit** is saved unprobed (there is no address).
- **Check again** (user, 2026-11-13) probes the **stored** key; how a key saved by migration or the operator's command comes to show as working.
- **Check state lives beside the section** (`HouseholdKeyChecks`), not in it: a section save is announced and drops every reader's cache, Telegram's bots included. A key whose fingerprint differs from the check's reads unchecked.
- **Never the key**: last `KeyCharactersShown` characters, none under `ShortestKeyShown`; Idealista's from its API key alone.
- No master key is **503**, never 500 or 400.
- **A key refused in a turn**: `RefusedKeyReportingChatClient` wraps only a household's own OpenRouter key (never the deployment's or Lemonade); 401 is reported, 402 is credit and is not. The report is an internal route, not a Redis event: Redis carries no proof of sender.
- `HouseholdKeysE2ETests` never saves a key: the home's turns read its keys (`admin.md`, "Tests").
