---
paths:
  - "McpServerWebSearch/*"
  - "McpServerWebSearch/McpTools/**"
  - "McpServerWebSearch/Modules/**"
  - "McpServerWebSearch/Settings/**"
  - "Domain/Tools/Web/Web*"
  - "Domain/Tools/Web/*Ref.cs"
  - "Domain/Tools/Web/Modal*"
  - "Domain/Tools/Web/ViewImageTool.cs"
  - "Domain/Tools/Web/BrowserFootprint.cs"
  - "Domain/Contracts/IWebBrowser.cs"
  - "Infrastructure/Clients/Browser/BrowserSession*"
  - "Infrastructure/Clients/Browser/BrowserTab.cs"
  - "Infrastructure/Clients/Browser/Tab*.cs"
  - "Infrastructure/Clients/Browser/StampPolicy.cs"
  - "Infrastructure/Clients/Browser/PlaywrightWebBrowser*.cs"
  - "Infrastructure/Clients/Browser/MainFrame*"
  - "Infrastructure/Clients/Browser/Modal*"
  - "Infrastructure/Clients/Browser/AccessibilitySnapshot*"
---

# Web browsing

## Overlays

- **Page text never steers the judge.** A control's name is cut to `ModalJudge.MaxNameLength` and its quotes escaped before it leaves the page; a control acting on the person's own data (delete, pay, buy, transfer) is never offered; the click is by index into the locator its name was read from.
- Change a judge question's wording only with `ModalJudgeJevTests` green — an eval probe, so a bare `dotnet test` skipping it is not green.

## Tabs (`docs/adr/0034`)

- **Tabs are invisible**: no handles or lists in any envelope or prompt; refs carry all routing (a `t-` namespace was declined).
- **A ref number is never reused within a session**, so a silent wrong target is unrepresentable. A stale ref refuses (superseded or closed), never remaps onto a reloaded page or falls back to another tab.
- **A ref is its element's for the document's life**: `web_snapshot` and `web_action` augment, never restamp — a restamp killed a multi-field form after its first fill, and 47 of 58 failed production actions named a ref a later snapshot had renumbered. Only a new document (browse, back, popup, a navigation that replaced it) draws all new numbers; a copied node's copied stamp is renumbered.
- **An action tells a new document by its mark, never by the address** (`DocumentMark`): a form posted to its own address is a new page under one url, and a fragment or `pushState` moves the url under one document. Where nothing marked the page (`DocumentReplaced` null), the address decides.
- **Nobody says beforehand that a gesture navigates**: the action waits out what the gesture set going (`GestureWatch`: its own xhr/fetch, then the navigation). No `waitForNavigation` flag comes back.
- **A page an action led to is read in place, never loaded again** (a posted form's answer is gone on a reload): `web_browse` of the address the action answered with reads the tab as it stands, once, in the context the browse names — a plain browse never reaches a person's tab, it is flagged instead (`SiteOpenAsPerson`).
- A popup that arrives late is discarded by the next action on its opener; real-browser tests wait for the adoption rather than assert on the click.
- **Every page read goes through `PageReads`**: `page.content()` and evaluate have no timeout of their own, and one hung page held a browse 35 minutes. `Browsing:WorkDeadlineMinutes` must stay above the slowest browse that ends on its own (two captcha solves already make 6 minutes).

## Dialogs

- **A page's question is never a yes nobody gave**: a `confirm` or `prompt` is cancelled and told, with its words, until the same action is repeated with `acceptDialog`; an `alert` and a `beforeunload` are accepted and told. Every dialog was once accepted unseen.

## Gestures

- **A gesture with no ref is done to the page** (`press`, `scroll`, `wait`), on the tab last touched, and answered like any other. A `wait` is for words the page must say, bounded by `WaitLimit`, and looks in every frame.
- **A click at a point is for what has no ref** (a map, a drawing), and its answer says what was under it: a miss is seen as one. It runs on the tab last touched, so a popup it opens is adopted late, like any the page opens on its own.
- **A gesture that cannot land says what stopped it** (`GestureBlock`), asked of the page, never read out of Playwright's log: disabled, hidden, or covered by what (with the refs on the cover). `force` is offered only for a cover.
- **`steps` is the tool's loop over single actions, never a second way to act** (`ExecuteStepsAsync`): it ends where going on would act on a guess — a failed step, a navigation (the later refs belonged to the page left), a question answered Cancel — and never passes `force` or `acceptDialog`, which are for a retry somebody decided on.
- **A file the page hands over is told and stopped, never kept** (`PageDownload`): the browser has nowhere a tool can read one from. A download is its navigation's end (`EndedInAFile`): the request neither fails nor commits, and waiting for either cost a click on an export link three minutes.
- **What the call got wrong is `InvalidRequest`** (a key the keyboard lacks, a direction that is none, a missing ref), never `Error`: that one is `internal_error`, which says try again.

## The action's diff

- **The diff says what the tree cannot**: words that appeared in an element with no role go under `text appeared:` (by `innerText`, so only what is rendered), and a field the browser or the page refused carries `[invalid: why]` — by `aria-invalid` or `:user-invalid`, never by `validity` alone (every empty required field is invalid before anyone touched it).
- **Where an action led to another page, the answer opens with what that page says** (`PageOpening`, its `main` where it names one): its controls alone cost a second call to learn the order went through. A page gone back to has been read, and is not told again.

## Snapshot

- **Reading a page never takes anything out of it**: a browse writes on the live document only image stamps and its read mark; styles, scripts, frames, drawings and small pictures' addresses come out of the parsed copy (`HtmlProcessor.StripNoise`). Taken out of the page, an icon-only link lost its ref and a hidden menu was listed.
- **The tree is what a person sees**: an open shadow root stands in for its host's children, which show only where a slot places them; an element made editable is a textbox whose value is what is written in it. A script that goes from a ref to its element uses `RefScripts.Deep` (`document.querySelector` does not look into shadow roots; Playwright's locators do).
- **A frame is listed where it shows, with its own document under it, in the page's one numbering** (at most 8 frames, 3 deep, 3 s each and 6 s in all; one under 30 px is nobody's to act in). A ref says nothing of its document: `FindRefAsync` looks in the page first, then each frame, and every script on the element runs in that frame. The read text only names a frame (`FrameMarkAttribute`).
- **A snapshot is cut down by what it lists, never by markup its reader was not shown**: `find` keeps the lines saying a word, under what they sit in (`SnapshotFind`), `near` the region around a ref. `find` cuts what is told, not what is numbered: the whole page is stamped. A selector that is not CSS is `invalid_argument`, never the browser's stack.
