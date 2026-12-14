---
paths:
  - "McpChannelSignalR/Attachments/**"
  - "McpChannelSignalR/Dictation/**"
  - "Domain/Agents/Attachment*"
  - "Domain/Contracts/IAttachmentSource.cs"
  - "Infrastructure/Agents/ChannelAttachmentSource.cs"
  - "Domain/Agents/Clip*"
  - "Domain/DTOs/Channel/Attachment*"
  - "Domain/DTOs/Channel/ClipStills.cs"
  - "Infrastructure/Clients/Transcription/**"
  - "Infrastructure/Clients/OpenRouterModelCapabilities.cs"
  - "McpServerSugary/Clips/**"
  - "Infrastructure/Clients/Video/**"
---

# Channel attachments, clips and dictation

- **Review copies** (ADR 0046): the channel's own conversation stays the delivery identity; the anchoring channel must spell its ids as a `ConversationIdentity`. `store_attachment` never overwrites. A copy is kept in its topic's space under the topic's agent.
- **No channel refuses a file over its kind or the model** (user's decision, 2026-12-05): only size and count. A model is sent as bytes only what `ModelInputs.Takes` (four picture types, a channel's clip; `image/jpg` and `image/pjpeg` are spelled `image/jpeg` where a reference is made and again when sent, `AttachmentKinds.Canonical`, since stored references keep the old spelling); anything else is landed in the sandbox and named to it, and out of reach is said where nothing landed. A person's PDF is read from its sandbox copy with `file_read`, never sent as it was (user's decision, 2026-12-05). `AttachmentCapability` is Sugary's alone. `AttachmentLimits.AllowedMediaTypes` stays for installed clients (null breaks them). A download of no kind is served as `application/octet-stream`, except a recording (`AttachmentKinds.IsRecording`, an explicit list), served as itself so `<audio>` plays it.
- **A clip is a video whose reference names its stills** (`ClipStills.IsClip`, an empty list included); a video a person sent names none and is never sent as bytes.
- **A reference crosses every boundary, never the bytes**: the stored `ChatMessage` keeps the `AttachmentReference`, hydrated on the way to the model only (ADR 0020). `fetch_attachment`/`store_attachment` are hidden from the model and never mounted (ADR 0021). Telegram stores nothing (ADR 0022); its old `<agentId>/<file_id>` spelling still reads (persisted histories carry it).
- **A file the model shows the person** (`file_show`) is never one of the model's pictures: its own envelope (`FsShownFileResult`, which no read's parses), its own store key (`callId#shown`) and reference (`shown-<call>`), and `ToolCallStep.Shown` beside `Images`. `ReplyDispatcher` hands it to every target as the answer goes out — a copy by `store_attachment` where answers are drawn, the file itself by `send_file` where they are not (Telegram) — then deletes the bytes. The tool refuses before any byte where the turn's anchor takes no file (`PersonFiles`, asked of the approval handler), a chat names only a copy it kept, and a worker is never offered the tool (`AgentSpecProjection.ForSubAgent`): its answers are not the reply's. `VfsFileShowTool.MaxBytes` stays under Kestrel's 30 MB body once base64 (`AShownFileAtItsCeiling_CrossesInOneCallAndIsKept`).
- **Every reference begins with its conversation's directory** (`AttachmentEndpointPaths.ConversationDirectory`): WebChat's store deletes and sweeps by it. A kept file with no `agentId` predates that metadata and was the home's.
- **A reference is never asked of another household's server** of the same name, and every fetch is signed as the turn it is for — hydration as the turn being sent now, never the stored message's.
- A WebChat download ticket opens for the person the hub checked alone.
- `SugarySettings.Agent` is pinned equal to `agentDefaults.byChannel.sugary`. An app ask's images are saved for the app's household.
- **Clips** (ADR 0045): a video goes as `input_video` (`MediaInputParts`), since the Responses adapter drops a video `DataContent`. A review copy of a clip has its own cap (20 MiB, under Kestrel's 30 MB body). Sugary's ffmpeg reads clips through the MP4/QuickTime and Matroska/WebM demuxers alone (`FfmpegTools.InputLimits`, shared with the agent's video reads; Sugary's recipe stays its own, silent and 20 s, pinned by `SugaryClipEncodingTests`).
- **Dictation audio is never stored or a message** — only its text.
  - **Lemonade's whisper rejects Opus in any container** (so WebChat sends WAV and Telegram decodes). The container is sniffed from the bytes, never the sender's mime type.
  - WebChat's capture constraints are a recorded mobile decision (`dictation.js` `_constraints`). **The graph must end at `ctx.destination`** (through a zero gain), no leaf nodes: Android records silence otherwise, and no desktop test catches it.
  - WebChat deliberately does not gate on confidence (the person reads the words first); Telegram does.
- **Attachment capability is discovered from the provider's model list, and permissive wherever the catalogue is silent** (a provider blip must not remove the feature).
