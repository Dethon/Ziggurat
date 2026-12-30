---
paths:
  - "McpChannelSignalR/Attachments/**"
  - "McpChannelSignalR/Dictation/**"
  - "WebChat.Client/wwwroot/dictation.js"
  - "Domain/Agents/Attachment*"
  - "Domain/Agents/Clip*"
  - "Infrastructure/Agents/ChannelAttachmentSource.cs"
  - "Domain/DTOs/Channel/Attachment*"
  - "Domain/DTOs/Channel/ClipStills.cs"
  - "Domain/Tools/FileSystem/VfsFileShowTool.cs"
  - "Domain/Tools/FileSystem/VisualStylesheet.cs"
  - "Infrastructure/HtmlProcessing/VisualReader.cs"
  - "WebChat.Client/Components/Chat/VisualFrame.razor"
  - "WebChat.Client/wwwroot/js/visuals.js"
  - "WebChat.Client/wwwroot/index.html"
  - "Infrastructure/Clients/Transcription/**"
  - "Infrastructure/Clients/OpenRouterModelCapabilities.cs"
  - "McpServerSugary/Clips/**"
---

# Channel attachments, clips and dictation

- **No channel refuses a file over its kind or the model** (user's decision, 2026-12-05): only size and count. A model is sent as bytes only what `ModelInputs.Takes`; anything else, a person's PDF included, is landed in the sandbox and named to it.
- **A reference crosses every boundary, never the bytes** (ADR 0020): hydrated on the way to the model only, signed as the turn being sent now, never asked of another household's server of the same name. `fetch_attachment`/`store_attachment` are hidden from the model.
- **Every reference begins with its conversation's directory**: WebChat's store deletes and sweeps by it.
- Old spellings still read, since persisted histories carry them: Telegram's `<agentId>/<file_id>`, `image/jpg`/`image/pjpeg`, a kept file with no `agentId` (the home's). `AttachmentLimits.AllowedMediaTypes` stays for installed clients (null breaks them).
- **A clip is a video whose reference names its stills**, an empty list included; a video a person sent names none and is never sent as bytes. It goes as `input_video`: the Responses adapter drops a video `DataContent`.
- **A file the model shows the person** (`file_show`) is never one of the model's pictures: its own envelope, store key and reference. A worker is never offered the tool. `MaxBytes` stays under Kestrel's 30 MB body once base64.
- **A visual's frame is safe only by its parts together**: a sandbox without `allow-scripts`, its policy and the page tamed of hints (`visuals.js`), and `frame-src 'none'` in `index.html`. With scripts, WebRTC leaves past every policy; without the taming, Firefox and Safari look up names the page hints at.
- **`VisualStylesheet`'s names are never renamed**: kept pages use them, and `file_show`'s description teaches them.
- A review copy (ADR 0046) is kept in its topic's space under the topic's agent; `store_attachment` never overwrites.
- **Attachment capability is permissive wherever the provider's catalogue is silent**: a blip must not remove the feature.

## Dictation

Its audio is never stored or a message, only its text.

- **Lemonade's whisper rejects Opus in any container**, so WebChat sends WAV and Telegram decodes. The container is sniffed, never the sender's mime type.
- WebChat's capture constraints are a recorded mobile decision (`dictation.js` `_constraints`). **The graph must end at `ctx.destination`**, or Android records silence, and no desktop test catches it.
- WebChat deliberately does not gate on confidence (the person reads the words first); Telegram does.
