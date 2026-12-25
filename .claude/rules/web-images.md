---
paths:
  - "Domain/Tools/Web/ViewImageTool.cs"
  - "Domain/Tools/Web/ImageRef.cs"
  - "Domain/Tools/Web/WebScreenshotTool.cs"
  - "McpServerWebSearch/McpTools/McpViewImageTool.cs"
  - "McpServerWebSearch/McpTools/McpWebScreenshotTool.cs"
  - "Infrastructure/Clients/Browser/*Image*"
  - "Infrastructure/HtmlProcessing/**"
---

# Page images (`docs/adr/0033`)

- **Entries cost body budget**, and one longer than the window goes out over budget: page by `nextOffset`, never by `maxLength`.
- The size filter needs rendered dimensions; markup `width`/`height` lie.
- **A fixture image must really load** (a `data:` URI, or `RouteAsync` with real bytes, awaiting `onload`): a 404ing one collapses under the filter and its ref vanishes, only under load.
- **A renderer that flattens a subtree must still list its pictures and never render a nested one twice.**
- **`ImageLabel.From` is the only label code**; the fetch script answers facts, never a label.
- `view_image`'s cap of 8 is `ViewImageTool.MaxPerCall` and two hand-synced descriptions.
- **Cross-origin fetches go anonymous**: CDNs send ACAO `*`, which a credentialed request fails against; don't "fix" it. Only wire rasters leave as served: SVG made the provider 400 the whole request.
- Never add an `ImageFetchStatus` the fetch path cannot produce. The no-vision refusal is agent-side: `ViewImageTool`'s own is kept for direct callers, not dead code.
- **`web_screenshot` is one viewport at a time, never a whole page**, and stamps nothing. Its size is the viewport's, so a point of it is a point `web_action` clicks.
