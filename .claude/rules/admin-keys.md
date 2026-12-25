---
paths:
  - "Accounts/Admin/KeysAdmin.cs"
  - "Accounts/Admin/ChatGptPlanAdmin.cs"
  - "Accounts/Keys/**"
  - "Accounts/ChatGpt/**"
  - "WebChat.Client/Pages/Admin/HouseholdKeysPage.razor"
  - "WebChat.Client/Components/Admin/ChatGptPlanForm.razor"
  - "WebChat.Client/State/Admin/HouseholdKeysStore.cs"
  - "Infrastructure/Agents/ChatClients/RefusedKeyReportingChatClient.cs"
---

# The admin API: keys and probes

- **A key is saved only after its provider was asked**: only a listed refusal rejects; 5xx, 429 and a timeout are unreachable, which saves with a warning.
- Brave has no free key check: every save or check spends one query, and its 422 is read by body.
- A Telegram token sits in the URL path: the probes' client has no request loggers, and the token is shape-checked first.
- **Never the key**: its last `KeyCharactersShown` characters at most. No master key is 503.
- **Check state lives beside the section** (`HouseholdKeyChecks`), not in it: a section save drops every reader's cache, Telegram's bots included.
- A key refused in a turn is reported over an internal route, not Redis, which carries no proof of sender; 401 is reported, 402 (credit) is not.
- **A ChatGPT plan is the home's alone** (user's decision, 2026-12-13). Its sign-in ends on the owner's own machine, so they paste the address back; it holds the code, so it is never logged, printed or put in an address of ours.
- **The refresh token never leaves accounts**; OpenAI replaces it at each refresh, so refreshes run one at a time and store the new one first.
- OpenAI's terms: the link says "Continue with ChatGPT", carries `data-oai-siwc-button`, and the owner is told whom the plan pays for before leaving.
