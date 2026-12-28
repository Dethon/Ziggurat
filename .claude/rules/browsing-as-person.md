---
paths:
  - "McpServerWebSearch/Handoff/**"
  - "McpServerWebSearch/McpTools/McpWebLogin*"
  - "McpServerWebSearch/McpTools/McpWebHandoffTool.cs"
  - "Domain/Tools/Web/AsMe*"
  - "Domain/Tools/Web/AsPerson*"
  - "Domain/Tools/Web/Login*"
  - "Domain/Tools/Web/Person*"
  - "Domain/Tools/Web/StorageStateFilter.cs"
  - "Domain/Tools/Web/WebLoginTool.cs"
  - "Domain/Tools/Web/WebHandoffTool.cs"
  - "Infrastructure/Clients/Browser/*Handoff*"
  - "Infrastructure/Clients/Browser/*Person*"
  - "Infrastructure/Clients/Browser/BrowserSession*"
  - "Infrastructure/Clients/Browser/BrowserTab.cs"
  - "Infrastructure/Clients/Browser/Tab*.cs"
---

# Browsing as a person

Logins are handed off, never typed by the model.

- **A person is their account**, never a channel's name for them; no account is refused. Nothing falls back to the anonymous context or another person. A fire acts only on its signed delegation (`delegations.md`).
- **`asMe` is asked of the person whatever the whitelist or a conversation's waived approvals say** (user's decision, 2026-12-28), since page text can make the model set it; remembering covers that tool on that registrable domain. `AsMeGate` reaches only a site the person holds a login for, which bounds a fire nobody is asked about. Known gap: a schedule written in the person's turn later runs as them; approving the write is the gate.
- **A page of the agent's own is lent, never copied** (`web_handoff`): not evicted or pruned while lent, given back as the person left it and read in place, since loading it again loses what they did.
- **A login's tab is outside every pool.** `web_login` and `web_handoff` are refused on any turn with an `OriginKind` and withheld from workers.
- The pages listener (8081) serves nothing else. **The link's GET only shows the page** (previewers prefetch); the POST claim spends the token.
- The live view reports text fields' rects, **never a value**. **Passkeys are refused by design**; don't detect the ask: it needs `main_world_eval`, which a bot check can see.
- A voice login's link goes only to the person's chat client, never in the tool's answer.
- **Remembered state is sealed** under `Logins:StateKey` with the user id as associated data: keep the layout, existing records and the kit's move copies must open. An unreadable record refuses, never browses logged out.
- **A save is an allowlist** (`StorageStateFilter.Only`), never made while a lease is open. `public_suffix_list.dat` is refreshed by hand.
- **No model tool reads, lists or forgets logins**: a page must not talk the agent into covering its tracks.
- **Password values, codes and card numbers never leave a snapshot**, in any context.
