# 04 — The conversation reaches the file tools and the launcher

Status: ready-for-agent

A required field at every step, never ambient: `FileSystemCaller` → `SandboxFileSystem.For` →
`ICommandRunner.RunAsync` (`LauncherRunner`, and `BashRunner`, which the outpost shares) →
`LauncherRequest` → `ExecRequest`, with no serde default. One safe spelling of the key, from
`ConversationScope.Build(agentId, conversationId)`: today's `ConversationDirectory` only swaps `:`, so
`7:42` and `7-42` collide.

## Done when

- A call with no conversation is refused by the sandbox, by name.
- Attachment landing binds the turn's context, so it is not the first thing refused.
- Nothing behaves differently yet: the key arrives and is logged in the exec's record.
