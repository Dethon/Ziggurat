---
paths:
  - "DockerCompose/camoufox/**"
  - "Infrastructure/Clients/Browser/Playwright*"
  - "Infrastructure/Clients/Browser/Modal*"
  - "Infrastructure/Clients/Browser/AccessibilitySnapshot*"
---

# The Camoufox container

- **Test fixtures reuse `camoufox:latest`**: rebuild it after touching `DockerCompose/camoufox/`.
- **Bumping `Microsoft.Playwright` is two-sided**: client and server minors must match exactly (else HTTP 428), so the Dockerfile's base image and `playwright-core` move with the .NET version (`CamoufoxPlaywrightVersionTests`). The driver's Node runs inside our images and may need new libraries (1.65 needed `libatomic1`, a prod outage 2026-11-30): build `McpServerWebSearch` and `McpServerApps` after any bump.
- **Every `patch-*.js` exits 1 when its anchor disappears.** After a Camoufox bump, rebuild without each patch in turn. Our scripts must never read `ariaLabelledByElements` (crashes the page, `CamoufoxLabelledByCrashTests`).
- **The launcher is the `camoucat` npm package** (upstream's name since 2026-12; not the retired `camoufox`, `@camoufox/camoufox` or `camoufox-js`). **The browser build is named apart from it** in the Dockerfile (`camoucat set` and `fetch`): 159.0-beta.47 dropped navigations under load. Move it only after a loaded soak (the whole suite beside a second one, several rounds).
- **A launcher bump can change the device a saved fingerprint presents** (camoucat 0.5.11 did, by repairing its screen): diff `launchOptions` for the deployment's own fingerprint file under the old and new image before deploying.
- **One device for the deployment's life**: the fingerprint in the `camoufox-identity` volume is the device; a site seeing a logged-in session from a new device challenges it. An unparseable file keeps the container down rather than drawing a new one.
- Moving the pin below 156.0.1-beta.32 needs `exclude_addons: ['UBO']` in `server.js` (uBlock stalled requests on older builds).
- **Our scripts run in an isolated world** (page objects through Xrays; indexing a `Uint8Array` throws): a script silently returning nothing after a bump is the first thing to check.
