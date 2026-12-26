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
---

# Blazor client UI (WebChat and the dashboard)

- **An icon is drawn, never typed** (user's standing rule; a repeated mistake): inline SVG, an `IconGlyph` in the app's `Components/Icons.cs` drawn by `<Icon>`. Never an emoji or dingbat (`&times;`, `▾`, `⚙`). The two clients keep separate sets on purpose.
- WebChat's filled and stroked glyphs never mix inside one control. A toggle is one icon rotated by `.toggle-icon.open`.
- Under `prefers-reduced-motion` progress indicators keep moving (a stopped spinner reads as a hang): a new one joins the exemptions in WebChat's `css/base.css`.
- **Neither client's component carries a `<style>`** (it is global, and drawn once per instance): CSS is a file per area in `wwwroot/css/`, linked in cascade order by `index.html`. The dashboard's chart colours are `ChartTheme`'s (ApexCharts writes SVG attributes CSS never reaches).
- **WebChat's service worker answers navigations with the app**: a page another service serves on the host must be in `otherServicesPages` (`service-worker.published.js`). Never reload `/browse/*` on activation: a login handoff link is single-use. A worker-update E2E must not route on its context.
- **A message is Markdown, never markup**: only through `ChatMarkdown`, never another `MarkupString` (a member's `<img onerror>` once ran in the owner's page).
- **The browser's clock is not the server's**: never compare a page-stamped time with a server-stamped one to pick the newer copy.
