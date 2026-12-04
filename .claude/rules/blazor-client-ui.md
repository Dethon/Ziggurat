---
paths:
  - "WebChat.Client/**/*.razor"
  - "WebChat.Client/wwwroot/**"
  - "WebChat.Client/Components/Icons.cs"
  - "WebChat.Client/Helpers/ChatMarkdown.cs"
  - "WebChat.Client/State/Topics/**"
  - "Dashboard.Client/**/*.razor"
  - "Dashboard.Client/wwwroot/**"
  - "Dashboard.Client/Components/Icons.cs"
  - "Dashboard.Client/Components/ChartTheme.cs"
  - "Tests/Unit/DrawnIconConformanceTests.cs"
  - "Tests/Unit/WebChat.Client/Components/**"
  - "Tests/Unit/Dashboard.Client/Components/**"
  - "Tests/E2E/WebChat/**"
  - "Tests/E2E/Dashboard/**"
---

# Blazor client UI (WebChat and the dashboard)

- **An icon is drawn, never typed** (user's standing rule; a repeated mistake). Every icon is inline SVG: an `IconGlyph` in the app's `Components/Icons.cs`, drawn by `<Icon>`. Never an `<svg>` in a component, never an emoji or dingbat in markup (`&times;`, `▾`, `⚙`, `⚠` were all here and wrong: the platform font draws them). A `→` in prose and an em dash for an absent value are punctuation. `DrawnIconConformanceTests` holds both halves; an exemption is a decision to argue for. The two clients keep separate icon sets on purpose.
- WebChat's filled (24-unit grid) and stroked glyphs never mix inside one control: it reads as a rendering bug.
- A toggle is one icon rotated by `.toggle-icon.open`, never two glyphs swapped.
- Under `prefers-reduced-motion` progress indicators keep moving (a stopped spinner reads as a hang): a new one joins the exemptions in WebChat's `css/base.css`.
- The dashboard's CSS is `wwwroot/css/app.css` alone: no `<style>` in a component, no `.razor.css`. A KPI figure is never cut (size via `--kpi-size`). Chart colours are `ChartTheme`'s (ApexCharts writes SVG attributes CSS never reaches). The phone's nav is the same `<nav class="sidebar">` (E2E selectors are strict).
- **WebChat's service worker answers navigations with the app**, so a page another service serves on the host (`/accounts/*`, `/browse/*`) must be in `otherServicesPages` (`service-worker.published.js`), or an installed app shows the chat instead. Never reload `/browse/*` on activation: a login handoff link is single-use. A worker-update E2E must not route on its context (an intercepted worker reinstalls every check).
- **A message is Markdown, never markup**: only through `ChatMarkdown`, never another `MarkupString` (pass 18: a member's `<img onerror>` ran in the owner's page).
- **The browser's clock is not the server's**: never compare a page-stamped time with a server-stamped one to pick the newer copy (a new topic dated ahead by the browser beat the server's copy; `TopicPaging.Merge`).
