---
paths:
  - "McpServerWebSearch/Handoff/**"
  - "McpServerWebSearch/McpTools/McpWebLogin*"
  - "McpServerWebSearch/McpTools/McpWebHandoffTool.cs"
  - "McpServerWebSearch/McpTools/McpWebBrowseTool.cs"
  - "McpServerWebSearch/Modules/ConfigModule.cs"
  - "McpServerWebSearch/Settings/McpSettings.cs"
  - "McpServerWebSearch/appsettings*"
  - "Domain/Contracts/IWebBrowser.cs"
  - "Domain/Tools/Web/AsMe*"
  - "Domain/Tools/Web/AsPerson*"
  - "Domain/Tools/Web/Login*"
  - "Domain/Tools/Web/Person*"
  - "Domain/Tools/Web/RegistrableDomain.cs"
  - "Domain/Tools/Web/StorageStateFilter.cs"
  - "Domain/Tools/Web/WebLoginTool.cs"
  - "Domain/Tools/Web/WebHandoffTool.cs"
  - "Domain/Tools/Web/WebBrowseTool.cs"
  - "Domain/Tools/Web/public_suffix_list.dat"
  - "Infrastructure/Clients/Browser/*Handoff*"
  - "Infrastructure/Clients/Browser/*Person*"
  - "Infrastructure/Clients/Browser/PlaywrightWebBrowser*.cs"
  - "Infrastructure/Clients/Browser/BrowserSession*"
  - "Infrastructure/Clients/Browser/BrowserTab.cs"
  - "Infrastructure/Clients/Browser/Tab*.cs"
  - "Infrastructure/Clients/Browser/StampPolicy.cs"
  - "Infrastructure/Clients/Browser/AccessibilitySnapshotService.cs"
---

# Browsing as a person

Logins are handed off, never typed by the model (`.scratch/web-identity/spec.md`).

- **A person is their account** (`Principal.Account.UserId`), never a channel's name for them; no account is nobody, refused. Nothing falls back to the anonymous context or another person.
- **A principal is only as true as the channel that stamped it.** A fire acts only on the delegation the agent signed (`.claude/rules/delegations.md`), never on a schedule JSON's `userId`, a server-stamped principal or its `Origin`.
- **`asMe` is asked of the person** — page text can make the model set it. `ToolApprovalChatClient` asks every `asMe: true` call whatever the whitelist says; remembering covers that tool on that registrable domain, never the tool, kept apart from the set the exec bridge reads. Server-side, `AsMeGate` reaches only a site the person holds a login for — that bounds a fire, which nothing asks. Known gap: a schedule written in the person's turn later runs as them; approving the write is the gate.
- **Contexts, not fingerprints, separate people**; a tab belongs to its context for life.
- **A page of the agent's own is lent, never copied** (`web_handoff`: a captcha, a card): while the person has it every intent answers `WithThePerson`, it is not evicted and its session not pruned (`BrowserTab.Lending`; a window it opens is lent with it). It goes back as they left it — at Done as the current tab, its refs gone, and read in place (`GivenBack`), since loading it again loses what they did. It holds no lease: nothing is being logged in to. What the person is asked to do is the agent's words, shown on the claimed page as text and never in the wake. A page not open as them says not to log in there.
- **A login's tab is outside every pool**: no ref, browse or action reaches it. `web_login` and `web_handoff` are refused on any turn with an `OriginKind` and withheld from workers (their calls carry the parent's context).
- The pages listener (8081) **serves nothing else**. **The link's GET only shows the page** (previewers prefetch); `POST …/claim` spends the token and sets a cookie on `Path=/browse/<household>` alone.
- **A handoff's hold on logins is one `HandoffLease`**, settled once by every exit — never a counter paired by hand.
- The live view reports text fields' rects, **never a value**; a field tap raises the keyboard as `type=password`. **Passkeys are refused by design** (no authenticator); don't detect the ask — it needs `main_world_eval`, which a login page's bot check can see.
- A voice login's link goes only to the person's chat client, never in the tool's answer.
- **Remembered state is sealed** under `Logins:StateKey` with the user id as associated data. Keep the layout (AES-GCM, version byte 2) — existing records and the tenant kit's move copies must open. An unreadable record refuses `asMe` and `web_login`, never browses logged out.
- **A save is an allowlist** (`StorageStateFilter.Only`): an unticked login's cookies and a third party's never reach disk; a domain shared with a remembered login is written. The save after use never runs while a lease is open; an oversized record drops IndexedDB, then localStorage, never cookies. `public_suffix_list.dat` is refreshed by hand.
- Forgetting strips only domains no remaining login covers (a shared Google session survives) and is refused while a lease is open.
- **No model tool reads, lists or forgets logins**: a page must not talk the agent into revoking a session or covering its tracks.
- **Password values never leave a snapshot**, in every context, nor a code or a card number by the field's `autocomplete`. A screenshot shows what the page shows.
