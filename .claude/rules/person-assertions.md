---
paths:
  - "Domain/Security/AssertionVerifier.cs"
  - "Domain/Security/AppChannels.cs"
  - "Domain/Security/ForwardedAccount.cs"
  - "Domain/Contracts/ISessionAccounts.cs"
  - "Domain/Monitor/ConversationGroup*.cs"
  - "Domain/Monitor/TurnRefusals.cs"
  - "Domain/Monitor/ChatMonitor.cs"
  - "Domain/Monitor/ApprovalRelay.cs"
  - "Domain/Contracts/IAccountStanding.cs"
  - "Infrastructure/Agents/HouseholdAccountStanding.cs"
  - "Infrastructure/Clients/Accounts/AssertionVerifierRegistration.cs"
  - "Infrastructure/Clients/Accounts/AccountsResolverClient.cs"
  - "Observability/OperatorGate.cs"
  - "Agent/App/AgentApi.cs"
  - "Agent/App/TopicMintingApi.cs"
  - "McpChannelSignalR/Hubs/SignedInConnectionFilter.cs"
  - "McpChannelSignalR/Hubs/ChatHub*.cs"
  - "McpChannelTelegram/Services/TelegramAccess.cs"
  - "McpChannelVoice/Services/TranscriptDispatcher.cs"
  - "McpServerSugary/App/Person.cs"
  - "McpServerSugary/Channel/SugaryChannel.cs"
  - "Tests/TestAssertions.cs"
---

# Person assertions

## Apps behind the proxy

- **Never the plain `X-Ziggurat-User`/`-Tenant`/`-Roles`** — anything on the compose network can write them. Apps admit through `AssertionVerifier.AdmitAsync`; a guest assertion is nobody to an app.
- **`chn` keeps an assertion for one route from opening another**: each `forward_auth` names its `?channel=`, the session check signs it, the app checks it. `usage`, `published-apps`, `persons-apps` and `apps` are signed by the service itself, never by a proxy block.

## Channels and the agent

- The agent believes `ChannelMessage.Assertion`, never the notification's `Principal`.
- Telegram keeps one at most half its life (`LinkCache:Linked`, conformance-checked); an app's ask is a person, never the guest.
- **Checked once, in `ConversationGroup`'s pump as the message arrives**, never when its turn comes up (a turn queued behind a long one would be refused) and never again. An assertion naming nobody is refused (`NamesNobody`) though `TokenVerifier` alone would pass it.
- A refusal still answers the channel (`RefusedTurnAnswer` + `StreamComplete`) so nothing waits.
- Chat commands and messages with `Origin` (fires, wakes, downloads) carry no assertion and are never refused for lacking one (`delegations.md`).
- The eval runs below the monitor; `EvalRun.Turn` stamps what the check would answer (`EvalRunTests`).

## The one exception

A built app's ask during `./check` carries the agent's own call token (`CheckCallToken`) instead of an assertion: believed only from the deployment's `apps` channel endpoint, only as `CheckCallVerifier` believes it, and **an assertion and a check token together are refused** (`BothAnAssertionAndACheck`).

## Disabled members

An assertion is as of when it was signed, so after verifying, the group asks `IAccountStanding` (over `AgentHouseholdConfig.DisabledPeople`, dropped on `PeopleChanged`); the household's suspension is asked first.

- A standing or suspension that cannot be read refuses (`StandingUnreadable`, `UncheckedAnswer`) — never says "suspended"/"disabled", **never lets through**.
- **Approvals are held to the same standing** (`ApprovalRelay`; user's decision, 2026-11-05): a pending question from a member disabled since is refused; an answer that lets something through counts only while its asker is active.
- A monitor without `IAccountStanding` asks nobody — `AddAgent` must register it.
