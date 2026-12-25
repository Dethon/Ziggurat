---
paths:
  - "McpServer*/McpTools/*.cs"
---

# MCP tools

- **Never write an `fs_*` tool**: they are derived from the backend (`virtual-filesystem.md`).
- No try/catch or `ILogger` for errors; the call-tool filter answers them.
- **A tool that declares no footprint runs alone**: declare `ReadOnly = true` or a `_meta` footprint (`FootprintTemplate`).
- **There is no MCP session.** Key per-caller state by `context.TryScope`, and when it is absent return a `ToolError`, never fall back: a shared bucket leaks across conversations.
