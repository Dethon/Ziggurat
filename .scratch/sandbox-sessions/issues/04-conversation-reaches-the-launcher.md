# 04 — The conversation reaches the file tools and the launcher

Status: resolved

A required field at every step, never ambient: `FileSystemCaller` → `SandboxFileSystem.For` →
`ICommandRunner.RunAsync` (`LauncherRunner`, and `BashRunner`, which the outpost shares) →
`LauncherRequest` → `ExecRequest`, with no serde default. One safe spelling of the key, from
`ConversationScope.Build(agentId, conversationId)`: today's `ConversationDirectory` only swaps `:`, so
`7:42` and `7-42` collide.

## Done when

- A call with no conversation is refused by the sandbox, by name.
- Attachment landing binds the turn's context, so it is not the first thing refused.
- Nothing behaves differently yet: the key arrives and is logged in the exec's record.

## Done

- `ConversationKey` (`Domain/Channels`): `<agent>.<conversation>`, each spelled with letters, digits
  and `-` as they are and anything else as `_xxxx`. Validated again in `protocol.rs`.
- Refused in `SandboxFileSystem.For` (every file tool) and in `LauncherRunner` (a command), with one
  message. An outpost passes no conversation, said explicitly, as it passes no bridge.
- The exec's record is one line on the unit's stderr (the container's log):
  `sandbox-launcher: exec conversation=<key> exit=<n> ms=<n>`, never the command.
- Test clients name a conversation through `McpTestSecret.Transport(conversation:)`;
  `SandboxE2EFixture.ConnectAsync(ct, conversation)` names another, which 05 and 06 need.
