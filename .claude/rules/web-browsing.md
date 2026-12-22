---
paths:
  - "McpServerWebSearch/*"
  - "McpServerWebSearch/McpTools/**"
  - "McpServerWebSearch/Modules/**"
  - "McpServerWebSearch/Settings/**"
  - "McpServerWebSearch/Services/**"
  - "Domain/Tools/Web/Vfs/**"
  - "Domain/Tools/Web/Web*"
  - "Domain/Tools/Web/*Ref.cs"
  - "Domain/Tools/Web/Modal*"
  - "Domain/Tools/Web/BotWallAdvice.cs"
  - "Domain/Tools/Web/ViewImageTool.cs"
  - "Domain/Tools/Web/BrowserFootprint.cs"
  - "Domain/Contracts/IWebBrowser.cs"
  - "Infrastructure/Clients/Browser/BrowserSession*"
  - "Infrastructure/Clients/Browser/BrowserTab.cs"
  - "Infrastructure/Clients/Browser/Tab*.cs"
  - "Infrastructure/Clients/Browser/StampPolicy.cs"
  - "Infrastructure/Clients/Browser/PlaywrightWebBrowser*.cs"
  - "Infrastructure/Clients/Browser/MainFrame*"
  - "Infrastructure/Clients/Browser/BotWalls.cs"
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
- **An element that came to stand for another item is numbered anew** (`RefScripts.Reuse`): a list drawn by index writes the next item into the row it has, and after a delete B's "Delete" was C's under B's ref. Each stamping pass writes down what every ref's element read as; the next takes the number off one that changed hands, and an action asks before it acts. Words that change in a row still its item's (a timer, a Play turned Pause) change nothing. **The diff tells a number that went though its line reads the same** (`Renumbered`): its two sides cancel out, and a form drawn anew lost every ref in silence.
- **A ref that names nothing any more is refused with what took its place** (`WithWhatIsNewAsync`, `newOnThePage`): the lines no listing had told, numbered as they are listed. Never acted on by likeness: which one is meant is the caller's to say.
- **An action tells a new document by its mark, never by the address** (`DocumentMark`): a form posted to its own address is a new page under one url, and a fragment or `pushState` moves the url under one document. Where nothing marked the page (`DocumentReplaced` null), the address decides.
- **Nobody says beforehand that a gesture navigates**: the action waits out what the gesture set going (`GestureWatch`: its own xhr/fetch, then the navigation). No `waitForNavigation` flag comes back.
- **A navigation that never answers is waited for once** (`MainFrameNavigationWatch.WaitAsync` says it ran out): the loops that follow a page's own navigations stop there, the page left standing is read and the action's `note` says so. What a document said of leaving is unsaid before each gesture and at each wait that ran out (`UnsayLeavingAsync`) — left said, every later action waited three navigation waits. A click that timed out with its navigation in flight landed, and is not told as a blocked element.
- **A page an action led to is read in place, never loaded again** (a posted form's answer is gone on a reload): `web_browse` of the address the action answered with reads the tab as it stands, once, in the context the browse names — a plain browse never reaches a person's tab, it is flagged instead (`SiteOpenAsPerson`).
- A popup that arrives late is discarded by the next action on its opener; real-browser tests wait for the adoption rather than assert on the click.
- **Every page read goes through `PageReads`**: `page.content()` and evaluate have no timeout of their own, and one hung page held a browse 35 minutes. `Browsing:WorkDeadlineMinutes` must stay above the slowest browse that ends on its own (two captcha solves already make 6 minutes).

## Checks against programs (`BotWalls`)

- **A check is told by its vendor's own marks, on a page that says little else**, never by words an article could use; the document alone is asked, since a page's globals are what a check watches. One its own script clears is waited out (`Patience`) and the page behind it read; still standing then, it is a person's. One that refused is never asked again. Told by a browse and by an action that led to one (`BotWallAdvice`).
- **DataDome's script on a page that answered fine is not its captcha**: every page of a site it protects carries it.

## Dialogs

- **A page's question is never a yes nobody gave**: a `confirm` or `prompt` is cancelled and told, with its words, until the same action is repeated with `acceptDialog`; an `alert` and a `beforeunload` are accepted and told. Every dialog was once accepted unseen. **A failed action tells them too**, and a failed step those of the steps before it: taken off the tab and left out of the error, a cancelled question was told to nobody. A tab keeps the last `MaxDialogsKept` between two calls.

## Gestures

- **A gesture with no ref is done to the page** (`press`, `scroll`, `wait`), on the tab last touched, and answered like any other. A `wait` is for words the page must say, bounded by `WaitLimit`, and looks in every frame.
- **A click at a point is for what has no ref** (a map, a drawing), and its answer says what was under it, by the ref the answer itself numbered (`UnderPoint`, asked again after the capture; into shadow roots and frames): a miss is seen as one, and the next step goes back to refs. It runs on the tab last touched, so a popup it opens is adopted late, like any the page opens on its own.
- **A drag ending at a point never scrolls**: the point was read off the screen as it stands, so a ref off it is refused rather than brought into view. The button comes up whatever happens.
- **Pictures are a fallback, suggested only where text falls short** (`PageLook`, told as `lookHint`): a gesture that should have changed something and did not, a good part of the screen drawn, controls nobody named. Silent on every other page and on a part asked for — a hint on an ordinary page makes every task pay for pictures. `web_action`'s `screenshot` adds to the answer and never replaces it or fails it.
- **A gesture that cannot land says what stopped it** (`GestureBlock`), asked of the page, never read out of Playwright's log: disabled, hidden, or covered by what (with the refs on the cover). `force` is offered only for a cover. **Its status says whether trying again is worth anything**: a cover or a slow element is `Timeout`, one disabled or not shown `NotActionable`, one that left `ElementNotFound` — all three once went out as the retryable `timeout`.
- **`steps` is the tool's loop over single actions, never a second way to act** (`ExecuteStepsAsync`): it ends where going on would act on a guess — a failed step, a navigation (the later refs belonged to the page left), a question answered Cancel — and never passes `force` or `acceptDialog`, which are for a retry somebody decided on.
- A download is its navigation's end (`EndedInAFile`): the request neither fails nor commits, and waiting for either cost a click on an export link three minutes.
- **What the call got wrong is `InvalidRequest`** (a key the keyboard lacks, a direction that is none, a missing ref), on an element as on the page, never `Error`: that one is `internal_error`, which says try again.

## Files (`/web`)

- **`/web` is a staging place, a directory per conversation**: the browser knows a conversation by its session id and the mount by its caller, and both must spell `ConversationScope.Build`, or a download lands where no file tool looks. Bounded per conversation (`Files:MaxAreaMegabytes`), swept `Files:KeepHours` after its last write, on the container's own disk. A call naming no conversation is refused, never served from a shared place.
- **A file the page hands over is kept there or said not to be, and the answer waits for it** (`PageFiles.KeepAsync`, which never throws; `PageDownload.Path` or `NotKept`): bounded by the conversation's room and `Files:DownloadSeconds`, never written over one already there, and the browser's own copy is deleted either way. The page suggests only a file's name (`WebFileArea.PathFor`), never where it goes. An address a browse finds to be a file is kept the same way. A browser given no areas (most tests) tells and stops.
- **A page is given only a file of the conversation's `/web`** (`upload`, `GiveFilesAsync`): the path resolves inside the area or the call is refused before the page is touched. **A file of any other mount is brought there by the agent as it sends the call** (`WebActionTool.UploadedFiles` declares where the call names files; `virtual-filesystem.md`, `BroughtFiles`), never by this server reaching out. Nothing else on the server's disk may ever resolve — it holds the sealed logins' key in its environment and every other conversation's files.

## The action's diff

- **The diff says what the tree cannot**: words that appeared in an element with no role go under `text appeared:` (by `innerText`, so only what is rendered), and a field the browser or the page refused carries `[invalid: why]` — by `aria-invalid` or `:user-invalid`, never by `validity` alone (every empty required field is invalid before anyone touched it).
- **Where an action led to another page, the answer opens with what that page says** (`PageOpening`, its `main` where it names one): its controls alone cost a second call to learn the order went through. A page gone back to has been read, and is not told again.

## Snapshot

- **Reading a page never takes anything out of it**: a browse writes on the live document only image stamps and its read mark; styles, scripts, frames, drawings and small pictures' addresses come out of the parsed copy (`HtmlProcessor.StripNoise`), and a link is shortened and read without its tracking there. Taken out of the page, an icon-only link lost its ref, a hidden menu was listed, and a later click followed a link without the parameter the site had put on it.
- **The tree is what a person sees**: an open shadow root stands in for its host's children, which show only where a slot places them; an element made editable is a textbox whose value is what is written in it. A script that goes from a ref to its element uses `RefScripts.Deep` (`document.querySelector` does not look into shadow roots; Playwright's locators do).
- **A frame is listed where it shows, with its own document under it, in the page's one numbering** (at most 8 frames, 3 deep, 3 s each and 6 s in all; one under 30 px is nobody's to act in). A ref says nothing of its document: `FindRefAsync` looks in the page first, then each frame, and every script on the element runs in that frame. The read text only names a frame (`FrameMarkAttribute`).
- **A frame's script is bounded, never its numbers taken back**: a frame draws at most `MaxFrameRefs`, and one given up on is counted as having drawn them all, since its script may still run and stamp. Only the script's own answer is waited for with a bound — a wait around a frame's whole subtree threw away the count of what had already been stamped, and the next frame drew the same numbers.
- **A frame's mark carries the capture's own token**, on the page and in the listing: a mark an earlier capture left is not this one's (two frames answered to one slot, and neither was listed), and a page cannot write one. **A name or a value is one line of the listing**, whatever the page wrote in it.
- **One line of a capture is `[focused]`, wherever the keyboard is** (a shadow root, a frame): whether a frame holds it is asked of the document around it, since a frame left keeps its last active element. Every click moves it, so the diff compares lines without it (`Compared`) and tells a move apart (`[focus on: …]`): counted as a change, a click that did nothing changed two lines.
- **A stamp's owner is the node the script stamped** (`StampedProperty`, which a copy does not carry), and only where no node says so the first in the document: a row copied above its original took the original's ref.
- **A snapshot is cut down by what it lists, never by markup its reader was not shown**: `find` keeps the lines saying a word, under what they sit in (`SnapshotFind`), `near` the region around a ref. `find` cuts what is told, not what is numbered: the whole page is stamped. A selector that is not CSS is `invalid_argument`, never the browser's stack.
