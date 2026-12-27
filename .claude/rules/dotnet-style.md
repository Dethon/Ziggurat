---
paths:
  - "**/*.cs"
---

# .NET style

- **Strongly prefer LINQ over loops**; a loop needs a reason (external mutation, control flow LINQ can't express, a measured hot path).
- Primary constructors for DI, `record` DTOs, `IReadOnlyList<T>` returns, `TimeProvider` for time.
- No XML doc comments; comment only "why".
- "Could not reach the other side" catches `HttpRequestException or SocketException`: HttpClient sometimes throws a bare `SocketException` (test with `Tests/FailsBare`). No bare `IOException`, except around a pure stream transport. **Asking the accounts service catches `AccountsUnansweredException`, or one of its two kinds, and nothing HTTP throws**: `AccountsWire` has judged it.
- **JSON somebody else wrote (an agent's file, a model's or a third party's answer, a page's call) is parsed by `WrittenJson`**, or after `HalfCharacters.Replaced` where it is only shown: a bare parse takes `"\ud83d"` and throws an `InvalidOperationException` at whoever reads that string.
