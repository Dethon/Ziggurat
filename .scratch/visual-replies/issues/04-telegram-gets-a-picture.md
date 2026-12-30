# Telegram gets a picture of a visual

Status: needs-triage
Blocked by: 01

## What

`ReplyDispatcher.HandOverShownFilesAsync` sends a shown file to a channel that draws no tool answers. For a marked page
it first asks the apps server for a picture, and sends that. No picture in 10 seconds, or any failure: the `.html`
file, as before.

- `mcp-apps` alone reaches `apps-browser`, so the call is a tool of that server hidden from the model, as its channel
  tools are.
- The page is opened with JavaScript off and no way out, not even the checks' egress proxy. Light theme, 800 px wide at
  twice the density, the full height.
- `send_file` already falls back to a document when Telegram refuses a photo's size or proportions.

## To settle first

- A household with the `apps` feature off must get pictures too: find what of the apps server its turns reach.
- Whether a picture takes one of the checks' slots (`CheckSlots`) or has a small allowance of its own: a long check
  must not hold up a reply.
- A very tall page: cut, or sent as a document.
