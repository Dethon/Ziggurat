---
paths:
  - "McpServerWebSearch/McpTools/**"
  - "McpServerWebSearch/Services/**"
  - "Domain/Tools/Web/Vfs/**"
  - "Domain/Tools/Web/Web*"
  - "Domain/Tools/Web/*Ref.cs"
  - "Domain/Tools/Web/Modal*"
  - "Domain/Tools/Web/BotWallAdvice.cs"
  - "Domain/Contracts/IWebBrowser.cs"
  - "Infrastructure/Clients/Browser/**"
---

# Web browsing

## Tabs and refs (`docs/adr/0034`)

- **Tabs are invisible**: no handles or lists in any envelope or prompt; refs carry all routing.
- **A ref is one element's for the document's life, and its number is never reused within a session.** `web_snapshot` and `web_action` augment, never restamp (47 of 58 failed production actions named a renumbered ref); only a new document draws all new numbers. An element that came to stand for another item is numbered anew (`RefScripts`).
- **A stale ref is refused with what took its place**, never remapped, never acted on by likeness.
- **Every way a tab gets to a page goes through `PageArrival`** (a browse, a gesture, back, a window a click opened), and "it navigated" is its `Landing` alone: follow, wait or tell a wall there, never in one route.
- **A new document is told by its mark, never by the address**: a form posted to its own address is a new page under one url, `pushState` the opposite.
- **Nobody says beforehand that a gesture navigates**: no `waitForNavigation` flag comes back. A navigation that never answers is waited for once.
- **A page an action led to is read in place, never loaded again**: a posted form's answer is gone on a reload.
- **A page is asked only through `BoundedPage`** (`BoundedPageConformanceTests`): Playwright gives a question, the mouse and the keyboard no timeout. The page's own document not answering closes the tab, a frame's is passed over, and a script that waits on purpose ends itself well inside the bound. `Browsing:WorkDeadlineMinutes` stays above the slowest browse that ends on its own (two captcha solves make 6 minutes).
- **A script asks what a ref or selector names, what is above an element or what is at a point through `RefScripts.Deep`**: `document`'s own do not look into shadow roots.
- **What a browse calls hidden a snapshot marks hidden, by `PageShown` alone**, with the ref it keeps; whether a gesture can land is Playwright's looser rule (user's decision, 2026-12-27).
- **A frame's numbers are never taken back**, even when its script is given up on: it may still stamp.

## Page text is untrusted

- **It never steers the overlay judge**: a control's name is cut and escaped, one acting on the person's own data (delete, pay, buy) is never offered, and the click is by index. Change a judge question's wording only with `ModalJudgeJevTests` green, an armed eval.
- **A page's question is never a yes nobody gave**: a `confirm` or `prompt` is cancelled and told until the action is repeated with `acceptDialog`. A failed action tells them too.
- **A bot check is told by its vendor's own marks, on a page that says little else**, never by words an article could use; the document alone is asked, since a page's globals are what a check watches. DataDome's tag (`js.datadome.co`) is on every page of a site it guards, its "not found" too, and is no wall.
- **`BotWalls` alone says a wall stands, and `WallPass` alone gets past one**: only for a browse that may ask for its page again. A solve costs money, so one is never asked over a ban, nor over what an action led to, whose button is told and never pressed (user's decision, 2026-12-26).
- A page suggests only a file's name, never where it goes. **Only a file of the conversation's `/web` is ever given to a page**: the server holds the sealed logins' key and every other conversation's files.

## Answers

- **A fact an excerpt of the search states is answered from it; one that changes, or could do harm wrong, is read on its page** (user's decision, 2027-01-02). `web_search`'s note and the skill both say it: change them together.
- **What the call got wrong is `InvalidRequest`**, never `Error` (`internal_error` says try again); a gesture that cannot land says what stopped it (`GestureBlock`), or that its control takes no such gesture (`GestureFit`), asked of the page, and its status says whether trying again is worth anything.
- **`steps` is a loop over single actions, never a second way to act**: it ends where going on would act on a guess, and never passes `force` or `acceptDialog`.
- **Pictures are a fallback, suggested only where text falls short** (`PageLook`): a hint on an ordinary page makes every task pay for them. A click at a point is for what has no ref.
- **Reading a page never takes anything out of it**: a browse writes only image stamps and its read mark; everything else is cut from the parsed copy (`HtmlProcessor.StripNoise`).
- **What a page's styles set apart or hide, what its shadow roots draw and what a selector names is written on a copy** (`PageCopy`, the marks in `PageMarks`), never on the page: `PageText` reads the marks, and every reading of a page's text (a browse, a window, `pageText`) starts from that copy.
- A snapshot is cut down by what it lists (`find`, `near`), never by markup its reader was not shown.
- `/web` is a directory per conversation: the browser's session id and the mount's caller must both spell `ConversationScope.Build`, or a download lands where no file tool looks.
