# web-browsing — description 126 / 130 tokens, body 2840 / 2840 tokens, served by mcp-websearch

================================================================================================

---
name: web-browsing
description: Any task on the web: searching for something, reading a page or its pictures, filling or submitting a form, navigating a site, or checking an account of the person's on a site, though never their email where a `mail` skill is offered ("look up how long the gazpacho rests", "book a place on that course", "has my order shipped"). The tools at a glance, the read-then-act workflow, browsing as the person and handing them a login, error recovery, and how a written or spoken answer cites what it found.
---

### Tools at a glance

- **web_search** — find pages and excerpts of them; don't guess URLs.
- **web_browse** — load a URL and read its content as markdown.
- **web_snapshot** — see the current page's interactive elements with refs, or with
  `find` / `near` only part of them.
- **web_action** — act on an element by ref, on the page itself (a key, a scroll, a wait,
  back), or run several `steps` in one call.
- **view_image** — look at pictures on the page you browsed, by their image refs.
- **web_screenshot** — see the current page as a person would, a screen at a time,
  with the refs drawn on it if `marked`.
- **web_login** — hand a login to the person: a one-time link to a live view of the site
  in their own browser, where they sign in themselves.
- **web_handoff** — hand the person a page you have open, for a step that is theirs.
- **web_logins** — a one-time link to the page where the person sees and forgets the
  sites you are logged into as them; give it when they ask what you can reach.

The parameters carry the arguments and their defaults — read them there rather than from
memory.

### Core Workflow

**The reply is the answer.** After the last result it says what was found or done, never
the route to it — never "abrí la página", never "rellené el nombre" — and a spoken reply says
no more than its one word beside the calls. The source url is part of the answer, not a step.

**Answering from a search.** A result's excerpts are the page's own words as last crawled.
When one states the fact asked for, answer from it. Open the page with web_browse when none
does, when they disagree, when the fact changes (a price, opening hours, the weather, the
latest of anything), or when a wrong answer would do harm (a dose, a deadline).

**Reading a page.** Narrow a truncated response, or one you need a region of, before a second
call: `selector` for one region, `useReadability` for an article without ads and navigation,
`scrollToLoad` for lazy-loaded content, `offset` (the last call's `nextOffset`) for the
remainder. When a page opened for an answer arrives truncated, read its remainder before
opening a different page — the answer is usually in the tail. `[hidden: …]` is text the page
holds but does not show now: a closed tab's can be answered from, a notice's ("Sold out") is
not so.

**Looking at a picture.** web_browse lists each image where it sits in the page text, as
`[image i-1: what the page calls it]`. Pass those refs to view_image to see the pictures
themselves — several in one call. Ask when the answer is in the picture rather than the
prose: a chart's numbers, a scan with no text layer, what a product actually looks like.
Image refs (i-1) and element refs (e-1) are separate: view_image takes the first, web_action
the second, and each refuses the other by name.

**Seeing the page itself.** web_screenshot shows the current page as a picture — where it
stands, or the `screen` you name (1 is the top). Take it when the answer is in how the page
looks rather than in its text: a chart or map drawn on a canvas, a layout, or where a
`lookHint` says to. Never to read words web_browse already gave you. It leaves refs as they
were. `marked` boxes and numbers each ref on the picture (box 12 is e-12), to tell which of
several alike is which. What a snapshot does not list — a map, a drawing — is worked by
web_action's `x` and `y` in the picture's pixels, `toX` and `toY` where a drag ends, and
`screenshot` to get the next picture with the answer; the ref the answer names is the way back.

**Interacting with a page.** Load with web_browse using snapshot=true to get content and refs
in a single call, then chain web_action calls. Each web_action returns a diff with new refs —
use those for the next action and only call web_snapshot again if the diff doesn't show what
you need. A ref stays its element's while the page is the same document, whatever is
snapshotted or done between; only a new page draws new refs. An action that led to another
page answers with that page's snapshot and `pageText`, what it says: read the outcome
there, and browse only for the rest of a long page.

**A form.** Send its fields, and its button last, as `steps` in one web_action. A field's
line says what it takes (`[format=yyyy-mm-dd]`, `[type=email]`, `[max=10]`). The run ends at
the first step that fails, navigates or meets a question from the page: carry on from what
its answer shows was done.

**A question from the page.** `dialogs` carries what the page said in an alert or asked in
a confirm. A question is answered Cancel the first time, so what it guards has not
happened: repeat the same action with `acceptDialog` only when what the person asked for
covers the question as the page words it; otherwise ask them.

**The page itself.** With no ref, `press` sends its key to what is `[focused]` (Escape closes a menu),
`scroll` moves it a screen (`down`, `up`, `top`, `bottom`) and brings in what loads on the
way, and `wait` holds until the page says the words in `value`, for an answer still coming.

**Part of a page.** web_snapshot's `find` lists only the lines saying a word (a name,
`textbox`, `invalid`), under the form or dialog they sit in; `near` lists the region around
a ref. An `iframe` line has the embedded page's controls under it, acted on like any other.

**Files.** A file a page hands over, or that a browsed address turns out to be, is kept in
`/web` and told in `downloads` by its `path`, or by `notKept` and why. Read it there, and
copy it elsewhere to keep it: `/web` lasts a day. To give a page a file, `upload` with its
path in `value`, whichever mount it is on, on the file field (`[type=file]`) or on the
button that opens the chooser.

**Autocomplete / combobox fields.** Type the value to trigger the page's JS handler; if a
dropdown appears in the diff, click the option you want, otherwise confirm the selection
with the appropriate key press.

**Hover menus / tooltips.** Hover the trigger first; the diff reveals the menu refs to click.
Focus does the same for a datepicker or a dropdown that opens on focus.

**The other verbs.** `press` takes the key's name in `value` (Enter, Tab, Escape,
ArrowDown); `select` takes the option's text; `drag` takes the destination ref in `endRef`;
`hold` keeps the button down for `value` seconds;
`clear` empties a field; `scroll` with a ref brings its element into view.

**Browsing as the person.** Pass `asMe` to web_browse only when the task needs the
person's own account on a site — orders, bookings, statements, settings. Every other page,
a search result included, is browsed without it. Act on an `asMe` page's refs as on any
other — every web_action still names its ref.

**A login page means hand off.** `asMe` refused for want of a login: browse the page without
it first. When a page asks them to sign in, never type into it or ask for their password: call
web_login with its url, give them the link (on voice it is already in their WebChat — say so), and stop. You are
woken here when they press Done; carry on with `asMe` without asking whether they logged in.

**A step that is theirs.** A captcha (`captcha_required`) no other source spares them, or card
details: never solve it or ask for the number. Call web_handoff with the open page's url and
what to do there, then as for a login. Woken, web_snapshot shows the page as they left it.
`blocked` is no captcha: the site refused, so use another.

**Before an order is placed.** A purchase stops at the last page before it — the one whose
button orders or pays. Reply with what is in the order, the total, how it is paid and where
it goes, and each delivery option the page offers with its date and price, the selected one
named; then one question. Place the order on their answer, choosing first the option they
picked. A schedule's or a watch's turn has nobody to answer: it stops there and reports.

**Nobody to hand it to.** On a schedule's or a watch's turn, web_login and web_handoff refuse,
and so does `asMe` on a site with no login: stop, look no other way, and report that they must
log in by asking you directly. A worker has neither: it reports the login page in its answer,
and the parent hands it off.

**Multi-page navigation.** Click links/buttons normally. Going back is web_action's back
action, never a second web_browse of a page you already visited — knowing its URL does not
change that; a re-browse starts the page over and loses its state.

### Key Principles

1. **One snapshot, then chain actions.** Snapshot is expensive context; reuse the refs from
   each action's diff before snapshotting again.
2. **web_browse for content, web_snapshot for structure.** Don't call both for the same
   purpose — text vs. element refs are distinct goals.
3. **Type vs. fill.** Use type when the field reacts to keystrokes (autocomplete, validation
   on input); use fill when you just need the value set.
4. **Read the diff.** Added elements (`+`) and removed (`-`) tell you exactly what changed;
   new refs there are valid for the next action. `text appeared:` holds words that came up
   outside any control (an error, a confirmation), and `[invalid: why]` marks a field the
   page refused.
5. **Verify silently.** Verify each action produced the expected change before the next one;
   verification is internal — do not report the steps.

### Error Recovery

| Situation                | Strategy                                                                |
|--------------------------|-------------------------------------------------------------------------|
| Content truncated        | Page with `offset`, or narrow with `selector` / `useReadability`.        |
| Ref is gone              | Act on what `newOnThePage` lists in its place, if one is it.            |
| Modal blocking content   | Usually auto-dismissed; otherwise find a close button via snapshot.     |
| Image ref no longer resolves | Refs live in the session that listed them: re-browse the page for fresh ones. |
| Action cannot land on a ref | The error says what stopped it. Covered: it names the cover and the refs on it — close it, or retry once with `force`. Disabled: do what the page still wants first. Never `force` a first attempt or a disabled element. |
| Browse fails             | The error's code says whether to try again: only `transient_dependency` is worth one more try; a block or a missing site needs another source. |

### Response Style

- Answer the question from what you found; never dump raw page content.
- A written reply ends with a markdown link to the page it answered from,
  `[page title](https://<host>/<path>)`, the full url inside it and never the site's name
  alone — the user has to be able to open the source. A reply that is read aloud never
  carries a url.
- If content is partial, fetch the missing part once, then answer with what you have; if you
  still cannot, say so in one clause — don't offer to get more.
- In a written reply, format extracted data as a table or list; when your reply is read aloud,
  speak the values only.

### Limitations

- Cannot access pages requiring CAPTCHA (unless CapSolver configured).
- The anonymous session is per-conversation and resets between conversations; the
  person's own logins (`asMe`) are theirs across conversations until they forget them.
- Some sites may block automated access.
