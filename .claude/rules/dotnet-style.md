---
paths:
  - "**/*.cs"
---

# .NET Coding Style

Formatting is `.editorconfig` and the pre-commit `dotnet format`; follow the surrounding code.

- Primary constructors for DI, `record` DTOs, `IReadOnlyList<T>` returns, `TimeProvider` for time.
- **Strongly prefer LINQ over loops**; a loop needs a reason (external mutation, control flow LINQ can't express, a measured hot path).
- No XML doc comments; comment only "why".

## HTTP calls

- "Could not reach the other side" catches `HttpRequestException or SocketException`: HttpClient sometimes throws a bare `SocketException` (test with `Tests/FailsBare`). No bare `IOException`, except around a pure stream transport (`McpFileSystemBackend`, `LemonadeChatClient`, an answer being read in `OpenRouterChatClient` and `ChatGptPlanHandler`).
