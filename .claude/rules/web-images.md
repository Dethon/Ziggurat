---
paths:
  - "Domain/Tools/Web/ViewImageTool.cs"
  - "Domain/Tools/Web/ImageRef.cs"
  - "Domain/Tools/Web/WebBrowseTool.cs"
  - "Domain/Contracts/IWebBrowser.cs"
  - "McpServerWebSearch/McpTools/McpViewImageTool.cs"
  - "Domain/Tools/Web/WebScreenshotTool.cs"
  - "McpServerWebSearch/McpTools/McpWebScreenshotTool.cs"
  - "McpServerWebSearch/McpTools/McpWebBrowseTool.cs"
  - "Infrastructure/Clients/Browser/*Image*"
  - "Infrastructure/Clients/Browser/PlaywrightWebBrowser*.cs"
  - "Infrastructure/HtmlProcessing/**"
---

# Page images (`docs/adr/0033`)

- **Entries cost body budget.** `HtmlConverter.Truncate` never cuts an entry in half, and an entry longer than the window goes out over budget rather than backing up to nothing — so page by `nextOffset`, never by `maxLength`.
- **The size filter needs rendered dimensions**; markup `width`/`height` lie.
- **A fixture image must really load**: a 404ing image collapses to its alt text, under the filter, and its ref vanishes — `SessionUniqueRefTests` failed only under load. Use a `data:` URI or `RouteAsync` with real bytes and await `onload`.
- **A renderer that flattens a subtree must still list its pictures and never render a nested one twice** — table cells once dropped every picture, and a nested table repeated a ref.
- **`ImageLabel.From` is the only label code**; the fetch script answers facts, never a label (a JavaScript copy disagreed). Its 500-character cap is a safeguard (120 cut real alts).
- `view_image`'s cap of 8 is spelled in `ViewImageTool.MaxPerCall` and two hand-synced descriptions.
- **Cross-origin fetches go anonymous** — CDNs send ACAO `*`, which a credentialed request fails against; don't "fix" it (it broke one implementation). Only wire rasters leave as served: SVG made the vision provider 400 the whole request.
- **The bytes cross at the agent's bridge, not here**: the server returns an image block and knows nothing of conversations; its Redis never carries page images.
- **Image store keys are `<callId>#<n>`, where `n` counts blank-line-separated paragraphs starting with `{`** — not pictures or content blocks. `McpImageLift` and `ReadImageHydration` compute it independently; they drifted once, and `PageImageRoundTripTests` holds them together.
- **Every refusal names its wall**; never add an `ImageFetchStatus` the fetch path cannot produce. The no-vision wall is agent-side: `McpViewImageTool` passes `modelAcceptsImages: true`, and `ViewImageTool`'s own refusal is kept for direct callers, not dead code.
- **`web_screenshot` is one viewport at a time, never a whole page** (oversized or unreadably downscaled), restamps nothing, and rides `view_image`'s wire with `screenshot: true`.
- **A marked screenshot numbers what a snapshot numbered, and stamps nothing itself**: the boxes are drawn in a closed shadow root for the one picture and taken off after it, whatever the capture did. Its size is the viewport's, so a point of it is a point `web_action` clicks (`PagePoint`): the envelope carries `width` and `height` because a model is shown the picture scaled.
