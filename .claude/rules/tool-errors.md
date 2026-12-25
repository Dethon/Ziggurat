---
paths:
  - "Domain/Tools/**"
  - "Domain/DTOs/FileSystem/**"
  - "Infrastructure/Utils/**"
  - "Mcp.Hosting/CallToolErrorFilter.cs"
  - "McpServer*/McpTools/**"
---

# Tool failures

- **Retryability belongs to the code, never the call site**; exceptions map through `ToolError.CodeFor` alone. A code missing from `ToolError.Codes` is not retryable.
- **"Not available" is four answers** (`CapabilityState`): absent `not_found`, not answering `transient_dependency` (the only retryable), not given to this caller `permission_denied`, can't do that `unsupported_operation`. The wrong one sent the model hunting for a typo in a name it got right.
- **What a file holds or a directory lists goes in `hint`, never `message`**: the message is kept with the metrics, which the operator reads for every household.
