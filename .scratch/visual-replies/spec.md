# Visual replies: a page the agent draws in the chat

Status: ready-for-agent
Date: 2026-12-30

Taken from T3 Code's "visual replies". The user settled two points on 2026-12-30: a visual runs no scripts, and
Telegram's picture is a second step.

## Problem

An answer that is best seen (glucose against meals, five flats side by side, a week of energy use, a trip) has two
forms today. A message is Markdown with HTML off (`ChatMarkdown`), and an `.html` file given to `file_show` is a chip
to download. A built app draws anything, but it is a repository, a check and a publish.

## The model

A **visual** is one self-contained HTML page, drawn where the reply shows its files. Its data is fixed when it is made:
it calls nothing, reads nothing and writes nothing. Whatever needs live data, sorting, filters or a write is a built app.

## Decisions

1. **No tool of its own.** `file_show` of an `.html`/`.htm` file draws it. The agent makes the page as any file, so a
   script can write it from the data and a correction is an edit.
2. **What is drawn.** A UTF-8 page of at most 5 MB that needs nothing a visual lacks: no script element, no event
   attribute, nothing loaded from outside itself (pictures and fonts are `data:`). Any other page is a file to
   download, as today, and the answer's note tells the model which of these it was.
3. **The mark.** `FsShownFileResult` says the page is drawn, and `ToolImages.ForThePerson` carries that to the
   `AttachmentReference` as an optional field, so a reply read again from the history draws the same. An installed page
   from before reads no mark and draws the chip. The mark is never what makes a page safe to draw: a client can send
   one. The frame is.
4. **The stylesheet is in the stored copy**, put there by `file_show` ahead of the page's own styles, so the page looks
   the same downloaded, on Telegram and in a picture: colours by name, eight series colours, the system font. Light by
   default, dark under `prefers-color-scheme`, and either by `data-theme` on the root. WebChat sets only that attribute,
   and sets it again when the theme is switched. The file in the mount is not changed.
5. **The frame** (WebChat):
   - `<iframe sandbox="allow-same-origin">` by `srcdoc`. **Never `allow-scripts` beside it**: the two together are no
     sandbox, on the origin the admin API shares.
   - WebChat puts a policy of its own first in the document: `default-src 'none'; style-src 'unsafe-inline';
     img-src data:; font-src data:; base-uri 'none'; form-action 'none'`.
   - WebChat's `index.html` carries `<meta>` `frame-src 'none'`. Without it a link in a visual navigates the frame
     off the machine. As a `<meta>` it ships in the page the service worker caches, together with the frame it guards.
   - The bytes come through the download ticket. `AttachmentEndpoints.Served` still answers HTML as bytes, so no address
     of WebChat's origin ever renders a page.
6. **Size.** As wide as the reply and as tall as its content, up to 80% of the window. A taller one is cut with a fade
   and opens full screen, where it scrolls; there is no second scroll inside the transcript. A visual keeps its last
   height while the topic is open, so a row drawn again does not jump.
7. **Links** in a visual open a new tab by the rule a message's links follow (`ChatMarkdown.IsSafe`, private today). WebChat handles
   the click; the frame never navigates.
8. **Controls**: open full screen and download, as a picture has. The frame's title is the page's `<title>`, else the
   file's name.
9. **Telegram** gets the `.html` file until ticket 04, then a picture. **Voice** is refused as today (`PersonFiles`).

## Why no scripts

Measured on 2026-12-30 in Chromium 160, Firefox 162 and WebKit 27.2 with Playwright 1.66.

| Frame | What got out |
| --- | --- |
| `allow-scripts`, closed policy | the frame navigating itself, `<meta refresh>`, a clicked link (WebRTC not tried) |
| the same, page with `frame-src 'none'` | WebRTC, in Chromium and WebKit |
| `allow-same-origin`, page with `frame-src 'none'` | nothing |

`webrtc 'block'` changed nothing in Chromium, and removing the constructor is undone by a nested frame. In the chosen
frame none of nine ways to run a script ran. Without scripts the page can also measure the frame directly and theme
it live; both, and a click heard by the page, work in all three engines.

`probe.mjs`, beside this file, repeats the test. Its control column, without the page's policy, must leak.

## What a visual can still do

Hover styles, `<details>`, CSS animation, and a tooltip from an SVG `<title>` (with a mouse, not a finger).

## Out of scope

Scripts, MCP Apps, finding text inside a visual, visuals in Sugary or built apps, WebChat's own fonts in the frame.

## Tickets

1. `01-a-page-is-judged-and-marked`: the judge, the mark and the stylesheet.
2. `02-the-frame-in-webchat`: the frame, its policy and its controls.
3. `03-the-model-knows-when`: the words, and an eval scenario.
4. `04-telegram-gets-a-picture`: the second step.

01 to 03 ship together: until 02 is in, a marked page is still a chip.

## Docs

`CONTEXT.md`: **Visual**, beside *Built app*. `.claude/rules/channel-attachments.md`: the frame's sandbox and the page's
`frame-src` hold each other up; the stylesheet's names are a contract between the words, `file_show` and WebChat.
`README.md`: one line under "Chat anywhere". No ADR unless asked.
