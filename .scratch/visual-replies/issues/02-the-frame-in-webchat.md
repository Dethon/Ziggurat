# WebChat draws a marked page in a closed frame

Status: ready-for-agent
Blocked by: 01

## What

- `AttachmentShape.Visual`, chosen by the mark, drawn by a component of its own from `MessageAttachments`.
- A script in `wwwroot/js/` fetches the bytes by the ticket's address, puts the policy first and sets `srcdoc`. The page's
  text never crosses the .NET interop and is never a `MarkupString`.
- It sets `data-theme` on the frame's root, now and on `themeManager.setTheme`; measures with a `ResizeObserver` on
  the frame's root; and opens a clicked link in a new tab where `ChatMarkdown.IsSafe` allows it.
- `<meta http-equiv="Content-Security-Policy" content="frame-src 'none'">` in `index.html`. WebChat has no other frame.
- Full screen: `ImageViewer` is made for pictures (fit, zoom, step through). Give the visual its own view if sharing
  bends that one.
- A page that cannot be fetched draws the chip.

`chat-scroll.js` already follows a row that grows. A visual above the view must not move what is being read.

## Tests first

- E2E, beside `ShowFileE2ETests`: a page is drawn live and when read again, as tall as its content, and follows a theme
  switch.
- E2E, hostile: the rows of `probe.mjs` in one page, against the real `index.html`. Nothing reaches the outside
  server and nothing runs. The test must fail with the `<meta>` removed, and with `allow-scripts` added.
- A client cannot get more by sending the mark itself: an uploaded page carrying it meets the same frame.
- The published service worker serves the `index.html` that has the policy.
- A phone's width: nothing scrolls sideways outside the frame.

Then look at it on a phone, in the installed app.
