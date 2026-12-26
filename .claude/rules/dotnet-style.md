---
paths:
  - "**/*.cs"
---

# .NET style

- **Strongly prefer LINQ over loops**; a loop needs a reason (external mutation, control flow LINQ can't express, a measured hot path).
- Primary constructors for DI, `record` DTOs, `IReadOnlyList<T>` returns, `TimeProvider` for time.
- No XML doc comments; comment only "why".
- "Could not reach the other side" catches `HttpRequestException or SocketException`: HttpClient sometimes throws a bare `SocketException` (test with `Tests/FailsBare`). No bare `IOException`, except around a pure stream transport. **Asking the accounts service catches `AccountsUnansweredException`, or one of its two kinds, and nothing HTTP throws**: `AccountsWire` has judged it.
