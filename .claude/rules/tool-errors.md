---
paths:
  - "Domain/Tools/**"
  - "Domain/DTOs/FileSystem/**"
  - "Infrastructure/Utils/**"
  - "Mcp.Hosting/**"
  - "McpServer*/McpTools/**"
---

# Tool failures

- **Every failure is one envelope** `{ ok, errorCode, message, retryable, hint? }`, from every server, and exceptions map through `ToolError.CodeFor` alone.
- **Retryability belongs to the code, never the call site**, and an envelope read off the wire is re-judged by this side's taxonomy — the same code once went out retryable from one tool and not another. A code missing from `ToolError.Codes` is not retryable.
- **"Not available" is four answers** (`CapabilityState`): absent `not_found`, not answering `transient_dependency` (the only retryable), not given to this caller `permission_denied`, can't do that `unsupported_operation` — the wrong one sent the model hunting for a typo in a name it got right.
- **What a file holds or a directory lists goes in `hint`, never `message`**: the message is kept with the tool-call metrics, which the operator reads for every household.
