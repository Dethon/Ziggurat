---
paths:
  - "DockerCompose/camoufox/**"
  - "Infrastructure/Clients/Browser/Playwright*"
  - "Infrastructure/Clients/Browser/Modal*"
  - "Infrastructure/Clients/Browser/AccessibilitySnapshot*"
  - "Infrastructure/Infrastructure.csproj"
---

# The Camoufox container

- **Test fixtures reuse `camoufox:latest`**: rebuild it after touching `DockerCompose/camoufox/`.
- **Bumping `Microsoft.Playwright` is two-sided**: the Dockerfile's base image and `playwright-core` move with the .NET version, minors exactly equal (else HTTP 428). The driver's Node runs inside our images and may need new libraries (`libatomic1`, a prod outage 2026-11-30): build `McpServerWebSearch` and `McpServerApps` after any bump.
- Every `patch-*.js` exits 1 when its anchor disappears; after a Camoufox bump, rebuild without each patch in turn. Our scripts must never read `ariaLabelledByElements` (crashes the page).
- **The launcher is the `camoucat` npm package** (upstream's name since 2026-12), and the browser build is pinned apart from it. Move the build only after a loaded soak: 159.0-beta.47 dropped navigations under load.
- **One device for the deployment's life**: the fingerprint in the `camoufox-identity` volume. A launcher bump can change the device it presents: diff `launchOptions` for the deployment's own file under the old and new image before deploying.
- Our scripts run in an isolated world (indexing a `Uint8Array` throws): a script silently returning nothing after a bump is the first thing to check.
