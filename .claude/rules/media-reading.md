---
paths:
  - "Domain/Contracts/IMediaReader.cs"
  - "Domain/Contracts/IDocumentReader.cs"
  - "Domain/Contracts/IReadImageStore.cs"
  - "Domain/Agents/Media*.cs"
  - "Domain/Agents/ReadImage*.cs"
  - "Domain/Agents/ReadClips.cs"
  - "Domain/Agents/ToolResult.cs"
  - "Domain/Tools/FileSystem/VfsFileReadTool*.cs"
  - "Infrastructure/Clients/Video/**"
  - "Infrastructure/Clients/Documents/**"
  - "Infrastructure/Agents/SoundListener.cs"
  - "Infrastructure/Agents/Mcp/QualifiedMcpTool.cs"
  - "Infrastructure/Agents/ChatClients/MediaInputParts.cs"
  - "Infrastructure/Agents/ChatClients/TurnInputs.cs"
  - "Infrastructure/**/*ReadImageStore.cs"
---

# `file_read` of pictures, videos, recordings and PDFs

- **`TurnInputs` is the one answer to what a turn's model may be shown**: `file_read` asks it at the read and every send asks it again, naming the household's plan only where the request goes to it first.
- **Every byte-free refusal precedes the first byte.** Only a video or a recording is re-encoded; a picture or PDF is sent as it is (`docs/adr/0029`). Hydration is onto a throwaway copy of the request.
- **A picture is sent only whole and as the kind its bytes are** (`PictureFile`), looked at when read and at every send: one cut short fails every later turn of its conversation.
- **Limits are `attachments`, by the model's vendor (`byVendor`), each at or under what its hosts were seen to take** (2026-12-23). Past one the oldest leave view together, down to half of it (`MediaInView`), decided off the conversation alone: a swap re-bills everything after it uncached (user's decision, 2026-11-27). Room a vendor has is no reason to raise one: every megabyte is waited for on every round. A plan's socket has room of its own (`onChatGptPlan`); its 1,500 pictures are unprobed past 300.
- `documentReading.maxSourceBytes` stays at or under every vendor's `maxPictureBytesPerRequest`, and one read of frames fits every vendor's limits, or a read is out of view on its next send.
- Claude refuses the whole request over one picture above 10 MB of base64, or past 20 pictures over one above 3000 px a side: such a picture is named, never sent.
- **A video or a recording inside a tool result is refused or dropped unseen, as Gemini does a PDF there** (probed 2026-12-05; only Astra was seen to take sound there): `MediaInputParts` moves them into one user-role message after the round's outputs, last, on the sent copy. An `input_audio` part with any field beside its own two 400s the whole request.
- **ffmpeg and qpdf run in the agent, not the sandbox** (user's decision, 2026-12-05), so keep the demuxer and protocol whitelists, the time budget, the concurrency and the source ceiling, which fails a pull past it rather than ending it. The audio list is never the video list widened.
- **A recording is played, or written down** (user's decision, 2026-12-23): `ISoundListener` where the model does not hear or a ChatGPT plan answers, at the read and never at a send. Never for a Lemonade turn (nothing of one leaves the box).
- No extracted text stands in for a PDF a model cannot read; it is pointed at the sandbox (user's decision, 2026-12-05). One too long for the model is named as that, never "read it again", or the model loops.
- `file_info` describes a video, with no metadata tool of its own (user's decision, 2026-12-23), from the file's ends alone.
- **Store keys are `ReadImageKey`'s alone and no history names one**: `ToolResult` counts them again out of the kept words, so a change to either loses the pictures of kept conversations.
