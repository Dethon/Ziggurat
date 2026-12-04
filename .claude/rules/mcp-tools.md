---
paths:
  - "McpServer*/McpTools/*.cs"
---

# MCP tools

- **Never write an `fs_*` tool** — they are derived from the backend (`.claude/rules/virtual-filesystem.md`).
- No try/catch or `ILogger` for errors in tool methods; the call-tool filter answers them.
- **A tool that declares no footprint conflicts with everything** (runs alone): declare `ReadOnly = true` or a `_meta` footprint (`FootprintTemplate`). Never teach the chat client a tool's name.
- **There is no MCP session**: `SessionId` is null and `ClientInfo.Name` is the agent. Key per-caller state by `context.TryScope`, and when it is absent return a `ToolError` — never fall back (a shared bucket leaks across conversations; a per-request one severs multi-call flows).
